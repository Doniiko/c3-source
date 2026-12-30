// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using UnityEngine;

namespace C3Lobby
{
    // What this computer is worth as a match's host: how fast one of its
    // cores computes, its threads and its free memory. The coordinator
    // compares the players of a room by it (Coordinator/HostAdvice.cs).
    internal static class C3ComputerCheck
    {
        // About a fifth of a second of one core in all. Other programs only
        // ever make a round slower, so the fastest one counts.
        private const int Rounds = 8;
        private static readonly TimeSpan Round = TimeSpan.FromMilliseconds(25);
        // Something else may keep the computer busy the first time: it is
        // measured again while the room is open, and the best one stays.
        private const int Times = 6;
        private static Task? measuring;
        private static int taken;
        private static volatile int speed;

        // Rounds of the same work in a second of one core; 0 before the first measurement.
        public static int Speed => speed;

        // On the main thread only.
        public static void MeasureAgain()
        {
            if (taken >= Times || measuring is { IsCompleted: false }) return;
            taken++;
            measuring = Task.Run(() => speed = Math.Max(speed, Measure()));
        }

        private static int Measure()
        {
            // Within one core's own cache: what the other cores do then hardly shows.
            var next = new int[1 << 15];
            uint seed = 2463534242;
            for (int index = 0; index < next.Length; index++)
            {
                seed ^= seed << 13;
                seed ^= seed >> 17;
                seed ^= seed << 5;
                next[index] = (int)(seed & (next.Length - 1));
            }

            double best = 0;
            float kept = 0;
            for (int round = 0; round < Rounds; round++)
            {
                long began = Stopwatch.GetTimestamp(), end = began + (long)(Round.TotalSeconds * Stopwatch.Frequency), now;
                int done = 0;
                do
                {
                    kept += Work(next, done);
                    done++;
                    now = Stopwatch.GetTimestamp();
                }
                while (now < end);
                best = Math.Max(best, done / ((now - began) / (double)Stopwatch.Frequency));
            }

            // The sum is used, so no compiler drops the work.
            return float.IsNaN(kept) ? 1 : Math.Max(1, (int)best);
        }

        private static float Work(int[] next, int round)
        {
            int at = round * 7919 & (next.Length - 1);
            float x = 1, y = 0.5f, sum = 0;
            for (int step = 0; step < 4000; step++)
            {
                at = next[at] ^ step;
                float dx = (at & 1023) - x, dy = (at >> 5) - y;
                float length = dx * dx + dy * dy + 1;
                if (length > 90000) x += dx * 0.01f;
                else y -= dy * 0.02f;
                sum += dx / length;
            }

            return sum;
        }

        public static int Threads => SystemInfo.processorCount;

        // In megabytes. Windows says what is free; elsewhere all of it is taken as half free.
        public static int FreeMemory()
        {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref status)) return (int)(status.AvailablePhysical >> 20);
#endif
            return SystemInfo.systemMemorySize / 2;
        }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, Load;
            public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, AvailableExtended;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
#endif
    }

    // One player's computer as the coordinator told it: the round trip to the
    // coordinator in milliseconds, and 1 slow, 2 usual or 3 fast.
    public sealed class C3CentralComputer
    {
#pragma warning disable CS0649 // Assigned by the JSON serializer.
        [Newtonsoft.Json.JsonProperty("id")]
        public string member = string.Empty;
        public int ping;
        public int grade;
        public bool lowMemory;
#pragma warning restore CS0649
    }

    // Measures this player's way to the coordinator and its computer while an
    // online lobby is open, and tells the coordinator, which answers every
    // player who should host (C3CentralRoom.Advice). An older coordinator
    // answers none of it, and nothing shows. The owner calls Update every frame.
    internal sealed class C3HostMeter
    {
        private static readonly TimeSpan FirstEvery = TimeSpan.FromSeconds(0.7), Every = TimeSpan.FromSeconds(10);
        // Enough round trips to say something, and as many as are kept.
        private const int Enough = 4, Kept = 9;
        // Told again once it changed by this much: milliseconds, and megabytes free.
        private const int PingStep = 15, MemoryStep = 1000;
        private const double SpeedStep = 1.08;

        private readonly C3CentralRoom room;
        private readonly List<int> trips = new();
        private long probeAt;
        private int probe;
        private (int Ping, int Free, int Speed)? told;

        public C3HostMeter(C3CentralRoom room)
        {
            this.room = room;
            // A new socket: the coordinator forgot what the old one told.
            room.JoinedRoom += () => told = null;
        }

        public void Update()
        {
            if (!room.Joined || room.IsClosed || room.Started || room.Controller.Length != 0) return;
            while (room.TryTakeRoundTrip(out int trip))
            {
                trips.Add(trip);
                if (trips.Count > Kept) trips.RemoveAt(0);
                if (trips.Count >= Enough) Tell();
            }

            long now = Stopwatch.GetTimestamp();
            if (now < probeAt) return;
            probeAt = now + (long)((trips.Count < Enough + 1 ? FirstEvery : Every).TotalSeconds * Stopwatch.Frequency);
            // A coordinator that never answers is asked no more than the slow way.
            if (trips.Count == 0 && probe >= Kept) probeAt = now + (long)(Every.TotalSeconds * Stopwatch.Frequency);
            room.Probe(++probe);
            // At once, and then with the slow probes.
            if (probe == 1 || trips.Count > Enough) C3ComputerCheck.MeasureAgain();
        }

        private void Tell()
        {
            int speed = C3ComputerCheck.Speed;
            if (speed == 0) return;
            var sorted = new List<int>(trips);
            sorted.Sort();
            int ping = sorted[sorted.Count / 2], jitter = sorted[^1] - sorted[0], free = C3ComputerCheck.FreeMemory();
            if (told is { } last && Math.Abs(ping - last.Ping) < PingStep && Math.Abs(free - last.Free) < MemoryStep &&
                speed < last.Speed * SpeedStep) return;
            told = (ping, free, speed);
            room.TellComputer(ping, jitter, speed, C3ComputerCheck.Threads, free);
            UnityEngine.Debug.Log($"C3 online: this computer for hosting: {ping} ms to the coordinator (varies by {jitter}), " +
                $"speed {speed}, {C3ComputerCheck.Threads} threads, {free} MB free.");
        }
    }
}
