// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Diagnostics;
using C3Net;

namespace C3Lobby
{
    // A member's comparison of its two ways to the host: once the direct one
    // stands, a second connection through the TURN relay is opened beside it
    // for some seconds and both answers are measured. Only the member takes
    // part; any host accepts the second connection.
    internal sealed class C3RouteTrial
    {
        public enum Step
        {
            None,
            Start,
            Decided
        }

        // A direct route this quick is never worth a relay.
        private const int GoodMilliseconds = 80;
        // The relay has to win by this much: it is one more thing to fail.
        private const int GainMilliseconds = 30;
        private const double SettleSeconds = 2;
        private const double MeasureSeconds = 4;
        private const double GiveUpSeconds = 15;

        private enum Phase
        {
            Waiting,
            Opening,
            Measuring,
            Done
        }

        private Phase phase;
        private long since;

        public uint Connection { get; private set; }
        public int DirectMilliseconds { get; private set; }
        public int RelayMilliseconds { get; private set; } = -1;
        public bool RelayIsFaster { get; private set; }

        // The host sent something on the trial connection: it is not closed.
        public bool Keep { get; set; }

        public static bool Faster(int directMilliseconds, int relayMilliseconds) =>
            directMilliseconds > GoodMilliseconds && relayMilliseconds > 0 &&
            relayMilliseconds + GainMilliseconds <= directMilliseconds;

        public void Reset()
        {
            phase = Phase.Waiting;
            since = 0;
            Connection = 0;
            RelayMilliseconds = -1;
            RelayIsFaster = false;
            Keep = false;
        }

        public void Started(uint connection)
        {
            Connection = connection;
            Enter(connection == 0 ? Phase.Done : Phase.Opening);
        }

        // The trial's connection failed; a finished comparison stands.
        public void Lost()
        {
            Connection = 0;
            if (phase == Phase.Opening || phase == Phase.Measuring) phase = Phase.Opening;
        }

        public Step Update(C3GnsLink link, uint hostConnection, bool connected)
        {
            if (phase == Phase.Done || !connected) return Step.None;
            if (since == 0) since = Stopwatch.GetTimestamp();
            double seconds = (Stopwatch.GetTimestamp() - since) / (double)Stopwatch.Frequency;
            if (!link.TryGetStats(hostConnection, out C3LinkStats direct)) return Step.None;
            if (phase == Phase.Waiting)
            {
                if (seconds < SettleSeconds) return Step.None;
                link.TryGetRoute(hostConnection, out _, out _, out bool relayed);
                DirectMilliseconds = direct.PingMilliseconds;
                if (!relayed && C3GnsLink.HasRelay && DirectMilliseconds > GoodMilliseconds) return Step.Start;
                phase = Phase.Done;
                return Step.None;
            }

            if (phase == Phase.Opening)
            {
                if (Connection != 0 && link.TryGetRoute(Connection, out _, out _, out bool relayed) && relayed)
                {
                    Enter(Phase.Measuring);
                    return Step.None;
                }

                return Connection == 0 || seconds > GiveUpSeconds ? Decide(link, direct, -1) : Step.None;
            }

            if (seconds < MeasureSeconds) return Step.None;
            return Decide(link, direct, link.TryGetStats(Connection, out C3LinkStats relay) ? relay.PingMilliseconds : -1);
        }

        private Step Decide(C3GnsLink link, C3LinkStats direct, int relayMilliseconds)
        {
            phase = Phase.Done;
            DirectMilliseconds = direct.PingMilliseconds;
            RelayMilliseconds = relayMilliseconds;
            RelayIsFaster = Faster(DirectMilliseconds, relayMilliseconds);
            if (Connection != 0 && !Keep)
            {
                link.Close(Connection, false);
                Connection = 0;
            }

            return Step.Decided;
        }

        private void Enter(Phase next)
        {
            phase = next;
            since = Stopwatch.GetTimestamp();
        }
    }
}
