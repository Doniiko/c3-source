// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3World
{
    // The pace a live watch plays at. The recording arrives in portions, each
    // about a second of the match, and the match itself runs as fast as its
    // rules and its server's computer let it: faster than real time in a fast
    // match, slower in one too big for the computer. A watch at a fixed speed
    // either falls behind for good or plays every portion out and stands
    // still until the next. This one measures how fast the match goes on by
    // the ticks its server reports, stays far enough behind it for the
    // portions to arrive in time, and changes speed gently.
    //
    // It reads real time and ticks only.
    internal sealed class C3LiveWatchPace
    {
        // How far back the portions count.
        internal const double WindowSeconds = 20;
        // No portion for this long is a paused match, not a slow one.
        internal const double PauseSeconds = 6;
        // What is kept over the latest portion.
        internal const double SpareSeconds = 0.5;
        internal const double MinimumSpareSeconds = 1.5;
        internal const double MaximumSpareSeconds = 5;
        // A distance from where the watch should be closes within about this long.
        internal const double SettleSeconds = 4;
        internal const double Slowest = 0.7;
        internal const double Fastest = 1.25;
        // Far behind, as after loading a big match, it hurries.
        internal const double FarSeconds = 6;
        internal const double Hurry = 1.6;
        // The speed changes by at most this much a second.
        internal const double ChangePerSecond = 0.4;

        // The server's reports, and how late the portions came behind them.
        private readonly Queue<(double Time, ulong Tick)> reports = new();
        private readonly Queue<(double Time, double Late)> portions = new();
        private double steppedAt = double.NaN;
        private double speed;
        private ulong newest;

        // Ticks a real second the match goes on at; 0 until known.
        internal double Rate { get; private set; }
        // Real seconds the picture stays behind the match.
        internal double Spare { get; private set; } = MinimumSpareSeconds;

        internal void Reset()
        {
            reports.Clear();
            portions.Clear();
            steppedAt = double.NaN;
            newest = 0;
            Rate = speed = 0;
            Spare = MinimumSpareSeconds;
        }

        // The tick the match is at, as the server last reported it: about
        // once a second. A paused match reports the same one.
        internal void Reported(double now, ulong tick)
        {
            if (reports.Count > 0 && tick <= latest.Tick) return;
            if (reports.Count > 0 && now - latest.Time > PauseSeconds)
            {
                reports.Clear();
                portions.Clear();
            }
            latest = (now, tick);
            reports.Enqueue(latest);
            while (reports.Count > 2 && now - reports.Peek().Time > WindowSeconds) reports.Dequeue();
            (double firstAt, ulong firstTick) = reports.Peek();
            if (now - firstAt >= 2) Rate = (tick - firstTick) / (now - firstAt);
        }

        private (double Time, ulong Tick) latest;

        // Where the match is now: its last report and the time since.
        private double Ahead(double now) => latest.Tick + Rate * Math.Min(now - latest.Time, 2);

        // The newest tick a portion brought.
        internal void Arrived(double now, ulong tick)
        {
            if (tick <= newest) return;
            // How far the match had gone on when its next portion came.
            if (Rate > 0 && newest > 0) portions.Enqueue((now, (Ahead(now) - newest) / Rate));
            newest = tick;
            while (portions.Count > 1 && now - portions.Peek().Time > WindowSeconds) portions.Dequeue();
            double latestPortion = 0;
            foreach (var portion in portions)
                if (portion.Late <= MaximumSpareSeconds) latestPortion = Math.Max(latestPortion, portion.Late);
            Spare = Math.Clamp(latestPortion + SpareSeconds, MinimumSpareSeconds, MaximumSpareSeconds);
        }

        // Real seconds the picture at position is behind where it should be.
        internal double Behind(double now, double position) =>
            Rate <= 0 ? 0 : (Ahead(now) - position) / Rate - Spare;

        // The speed to play at now, standing at position; current until the
        // pace is known.
        internal float Speed(double now, double position, int ticksPerSecond, float current)
        {
            double passed = double.IsNaN(steppedAt) ? 0 : Math.Clamp(now - steppedAt, 0, 1);
            steppedAt = now;
            if (speed <= 0) speed = current;
            if (Rate <= 0 || ticksPerSecond <= 0) return current;
            double behind = Behind(now, position);
            double share = Math.Clamp(1 + behind / SettleSeconds, Slowest, behind > FarSeconds ? Hurry : Fastest);
            double wanted = Rate * share / ticksPerSecond;
            double change = ChangePerSecond * passed;
            speed = Math.Clamp(Math.Clamp(wanted, speed - change, speed + change),
                C3MatchSpeeds.Minimum, C3MatchSpeeds.Maximum);
            return (float)speed;
        }
    }
}
