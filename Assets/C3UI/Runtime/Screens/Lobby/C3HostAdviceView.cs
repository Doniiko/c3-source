// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;

namespace C3UI.Screens.Lobby
{
    // Which player of a room should host it, by lobby player ids. Best: null
    // for none known. Why: connection, computer or memory; empty when the
    // best one hosts already.
    public sealed class C3HostAdviceView
    {
        // Ping: to the coordinator, in milliseconds. Grade: 1 slow, 2 usual, 3 fast.
        public readonly struct Computer
        {
            public Computer(int ping, int grade, bool lowMemory)
            {
                Ping = ping;
                Grade = grade;
                LowMemory = lowMemory;
            }

            public int Ping { get; }
            public int Grade { get; }
            public bool LowMemory { get; }
        }

        public C3HostAdviceView(int? best, string why, IReadOnlyDictionary<int, Computer> computers)
        {
            Best = best;
            Why = why;
            Computers = computers;
        }

        public int? Best { get; }
        public string Why { get; }
        public IReadOnlyDictionary<int, Computer> Computers { get; }
    }
}
