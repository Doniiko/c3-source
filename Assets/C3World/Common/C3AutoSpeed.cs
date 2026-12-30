// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3World
{
    // The Automatic speed rule: a server that cannot play the chosen speed
    // plays a lower one for everybody, a step at a time, and climbs back
    // once its ticks leave room for it. Without the rule such a match runs
    // late instead: its clients' clocks outrun the server's and stutter.
    // It reads real time and tick costs only, never the world.
    internal sealed class C3AutoSpeed
    {
        internal const float Step = 0.1f;
        internal const double WindowSeconds = 1;
        // One long tick is no slow match: this many windows in a row are.
        internal const int LateWindows = 3;
        // A match lowered already that still falls behind goes on sooner.
        internal const int StillLateWindows = 2;
        // The share of its ticks in time a window needs, and the share of
        // real time the ticks may take.
        internal const double LatePace = 0.95;
        internal const double FullLoad = 0.98;
        // The load the next step up may be expected to bring.
        internal const double RoomLoad = 0.85;
        internal const int RoomWindows = 6;
        internal const int MaximumRoomWindows = 60;
        // A step up that had to be taken back within this many windows
        // doubles the wait before the next.
        internal const int RegretWindows = 20;

        private double windowStart = double.NaN;
        private long windowTicks;
        private double windowBusy;
        private int late, room, sinceRise = int.MaxValue;
        private int roomWanted = RoomWindows;

        // Forgets what it measured: the match paused, or its speed was set.
        internal void Reset()
        {
            windowStart = double.NaN;
            late = room = 0;
            sinceRise = int.MaxValue;
            roomWanted = RoomWindows;
        }

        // Whether Update has anything to do; most frames it does not.
        internal bool Due(double now) => !(now - windowStart < WindowSeconds);

        // Skips the time that passed without measuring it.
        internal void Suspend() => windowStart = double.NaN;

        // now: real seconds; ticks and busy: the ticks played so far and the
        // real seconds they took. The speed to play at, which is `speed`
        // unless a window just ended that changes it.
        internal float Update(double now, long ticks, double busy, float speed, float chosen, float floor, int ticksPerSecond)
        {
            if (double.IsNaN(windowStart))
            {
                Begin(now, ticks, busy);
                return speed;
            }

            double seconds = now - windowStart;
            if (seconds < WindowSeconds) return speed;
            long played = ticks - windowTicks;
            double spent = busy - windowBusy;
            Begin(now, ticks, busy);
            double wanted = seconds * ticksPerSecond * speed;
            double load = spent / seconds;
            // The share of real time the ticks need at a speed. A match that
            // catches up spends all its time too, with ticks that fit.
            double Need(float at) => spent / played * ticksPerSecond * at;
            if (sinceRise < int.MaxValue) sinceRise++;

            // The floor never raises a speed chosen below it.
            floor = Math.Min(floor, chosen);
            if (played < wanted * LatePace || load > FullLoad && Need(speed) > LatePace)
            {
                room = 0;
                late++;
                if (late < (speed < chosen ? StillLateWindows : LateWindows) || speed <= floor) return speed;
                late = 0;
                if (sinceRise <= RegretWindows) roomWanted = Math.Min(roomWanted * 2, MaximumRoomWindows);
                sinceRise = int.MaxValue;
                return Math.Max(floor, OnGrid(speed - Step));
            }

            late = 0;
            if (speed >= chosen) return speed;
            float next = Math.Min(chosen, OnGrid(speed + Step));
            if (played == 0 || Need(next) > RoomLoad)
            {
                room = 0;
                return speed;
            }

            if (++room < roomWanted) return speed;
            room = 0;
            sinceRise = 0;
            return next;
        }

        private void Begin(double now, long ticks, double busy) => (windowStart, windowTicks, windowBusy) = (now, ticks, busy);

        private static float OnGrid(float speed) => (float)(Math.Round(speed * 10d) / 10d);
    }
}
