// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using C3Runtime;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace C3Net
{
    // IC3NetworkLink over GameNetworkingSockets through c3net: encrypted UDP
    // connections with lanes, congestion control and fragmentation.
    internal sealed class C3GnsLink : IC3NetworkLink
    {
        // A message up to this size; larger sends fail (GameNetworkingSockets'
        // k_cbMaxSteamNetworkingSocketsMessageSizeSend).
        public const int MaximumMessageBytes = C3NetworkLimits.MaximumMessageBytes;
        private const int EventCapacity = 32;
        private const int RecvBufferBytes = 16 * 1024 * 1024;
        private const int RecvBufferMessages = 64 * 1024;
        // Public STUN servers for ICE; the stun setting overrides them.
        private const string DefaultStunServers = "stun.cloudflare.com:3478,stun.l.google.com:19302";

        // GameNetworkingSockets is one native library per OS process: its
        // start, its global configuration and its peer identity are shared by
        // every C3Process root in it.
        [C3ProcessShared("the native library's start count, one per OS process")]
        private static int users;
        [C3ProcessShared("the native library's simulated conditions, global to it")]
        private static C3NetConditions? fakeConditions;
        [C3ProcessShared("the configuration whose -c3-net-fake and stun the native library starts with")]
        private static C3Config? configured;
        // The link that accepts peer-to-peer connections: a connection request
        // signal goes to it.
        [C3ProcessShared("the native library's one peer-to-peer listener")]
        private static C3GnsLink? peerListener;

        private readonly byte[] events = new byte[EventCapacity * C3GnsNative.EventBytes];
        private readonly byte[] logLine = new byte[1024];
        private readonly byte[] signalPeer = new byte[64];
        private byte[] signal = new byte[2048];
        private byte[] received = new byte[64 * 1024];
        private int link;
        private static readonly TimeSpan DirectTimeout = TimeSpan.FromSeconds(2);
        private readonly Dictionary<uint, (string Identity, long Started, TimeSpan Timeout)> directAttempts = new();
        // The caller keeps the original handle across fallback; native handles change.
        private readonly Dictionary<uint, uint> replacements = new();
        private readonly Dictionary<uint, uint> originals = new();
        private readonly HashSet<uint> abandoned = new();
        private readonly Dictionary<uint, string> outgoingPaths = new();
        // The native handles whose first event Poll has handed over.
        private readonly HashSet<uint> reported = new();
        // GameNetworkingSockets may deliver a peer-to-peer connection's first
        // messages some milliseconds before it reports the connection. Users
        // know a connection by its event and ignore what comes before, and a
        // server says its hello once: Receive holds these until the event.
        private readonly List<(uint Connection, int Lane, byte[] Bytes)> early = new();
        private int earlyBytes;
        private readonly C3PeerSignals signals;

        // Lanes by index with their priorities (lower first) and weights
        // among equal priorities. signals: the channel its owner carries its
        // peer-to-peer signals through; without one nobody carries them.
        public C3GnsLink(int[] lanePriorities, ushort[] laneWeights, C3PeerSignals? signals = null)
        {
            this.signals = signals ?? new C3PeerSignals();
            Acquire();
            link = C3GnsNative.LinkCreate(lanePriorities.Length, lanePriorities, laneWeights);
            if (link <= 0)
            {
                Release();
                throw new InvalidOperationException("c3net could not create a link.");
            }
        }

        // The configuration whose -c3-net-fake and stun apply when the native
        // library starts; every C3Process sets its own when it is built.
        public static void Configure(C3Config config) => configured = config;

        // Simulated network conditions for every connection of the process,
        // from now on; -c3-net-fake sets them at start.
        public static void SetFakeConditions(C3NetConditions conditions)
        {
            fakeConditions = conditions;
            if (users > 0) conditions.Apply();
        }

        // A process-wide GameNetworkingSockets configuration value
        // (ESteamNetworkingConfigValue key) while a link is open; false when
        // the library refuses it.
        public static bool SetConfig(int key, float value) => C3GnsNative.SetConfig(key, value) == 0;

        // ICE servers for peer-to-peer connections started from now on, for the
        // whole process: comma-separated "stun:host:port" and "turn:host:port"
        // lists, with one TURN user name and password per TURN server.
        public static void SetIceServers(string stun, string turn, string turnUsers, string turnPasswords)
        {
            IceServers = (stun, turn, turnUsers, turnPasswords);
            C3GnsNative.SetIce(stun, turn, turnUsers, turnPasswords);
        }

        // The last SetIceServers: a match server child gathers its candidates
        // with the same servers (C3ServerProcess.SendIceServers).
        [C3ProcessShared("the native library's ICE servers, global to it")]
        public static (string Stun, string Turn, string TurnUsers, string TurnPasswords) IceServers { get; private set; } =
            (string.Empty, string.Empty, string.Empty, string.Empty);

        // The process's random peer-to-peer identity ("str:c3-..."), which
        // peers connect to; the same for every link of the process.
        public string Identity => ProcessIdentity;

        // While any link exists.
        public static string ProcessIdentity
        {
            get
            {
                if (users == 0) throw new InvalidOperationException("No GameNetworkingSockets link is open.");
                byte[] identity = new byte[64];
                C3GnsNative.Identity(identity, identity.Length);
                return Text(identity);
            }
        }

        // Accepts peer-to-peer connections; their requests come through
        // C3PeerSignals. One link of a process listens.
        public void ListenPeers()
        {
            if (C3GnsNative.ListenPeers(link) != 0)
            {
                throw new InvalidOperationException("c3net could not listen for peers.");
            }

            peerListener = this;
            // Its joiners choose their own routes.
            relayOnly = false;
        }

        // While set, this process connects to its peers only through a TURN
        // relay: the direct route was measured and is much slower
        // (C3RoomPeers). A relay that does not answer falls back to ICE.
        [C3ProcessShared("the route its room measured, for the match's link too")]
        public static bool PreferRelay { get; set; }
        // Whether incoming signals lose the peer's direct addresses. Without
        // them ICE finds no direct route, whatever this side offers.
        [C3ProcessShared("follows the process's last peer-to-peer connection")]
        private static bool relayOnly;
        private static readonly TimeSpan RelayTimeout = TimeSpan.FromSeconds(12);

        public static bool HasRelay => IceServers.Turn.Length != 0;

        // A connection through a TURN relay only; the caller closes it.
        public uint ConnectPeerByRelay(string identity)
        {
            if (!HasRelay) return 0;
            C3PeerEndpoint peer = C3PeerEndpoint.Parse(identity);
            // The library reads the allowed routes as it creates a connection.
            C3GnsNative.SetConfig(C3GnsNative.ConfigIceEnable, C3GnsNative.IceEnableRelay);
            relayOnly = true;
            uint connection = C3GnsNative.ConnectPeer(link, peer.Identity);
            C3GnsNative.SetIce(IceServers.Stun, IceServers.Turn, IceServers.TurnUsers, IceServers.TurnPasswords);
            if (connection == 0)
            {
                relayOnly = false;
                return 0;
            }

            outgoingPaths.Add(connection, "ICE relay");
            return connection;
        }

        // The peer's direct candidates get an address type the library does
        // not know, of the same length, so it drops them and keeps the relay's.
        internal static void KeepRelayCandidates(byte[] signal)
        {
            BlankCandidates(signal, "typ host");
            BlankCandidates(signal, "typ srflx");
            BlankCandidates(signal, "typ prflx");
        }

        private static void BlankCandidates(byte[] signal, string type)
        {
            for (int start = 0; start + type.Length <= signal.Length; start++)
            {
                int length = 0;
                while (length < type.Length && signal[start + length] == type[length]) length++;
                if (length != type.Length) continue;
                for (int index = 4; index < type.Length; index++) signal[start + index] = (byte)'x';
            }
        }

        // A hosted endpoint tries IP first; its ICE fallback is signaled
        // through C3PeerSignals. A Connected or Closed event follows.
        public uint ConnectPeer(string identity)
        {
            C3PeerEndpoint peer = C3PeerEndpoint.Parse(identity);
            if (PreferRelay)
            {
                uint relayed = ConnectPeerByRelay(identity);
                if (relayed != 0)
                {
                    directAttempts.Add(relayed, (peer.Identity, Stopwatch.GetTimestamp(), RelayTimeout));
                    return relayed;
                }
            }

            relayOnly = false;
            if (peer.Direct is { } direct)
            {
                uint attempt = C3GnsNative.Connect(link, NumericAddress(direct.Address), direct.Port);
                if (attempt != 0)
                {
                    directAttempts.Add(attempt, (peer.Identity, Stopwatch.GetTimestamp(), DirectTimeout));
                    outgoingPaths.Add(attempt, "direct");
                    return attempt;
                }
            }

            uint connection = C3GnsNative.ConnectPeer(link, peer.Identity);
            if (connection == 0)
            {
                throw new InvalidOperationException($"c3net could not connect to peer {identity}.");
            }

            outgoingPaths.Add(connection, "ICE direct");
            return connection;
        }

        // The peer's identity and the route a connection uses: the remote
        // address, or a TURN relay. GameNetworkingSockets clears a relayed
        // route's address and never says which TURN server it chose, so a
        // relay names the configured ones.
        public bool TryGetRoute(uint connection, out string identity, out string route)
            => TryGetRoute(connection, out identity, out route, out _);

        public bool TryGetRoute(uint connection, out string identity, out string route, out bool relayed)
        {
            byte[] identityText = new byte[64];
            byte[] addressText = new byte[64];
            int flags = C3GnsNative.Route(NativeConnection(connection), identityText, identityText.Length, addressText, addressText.Length);
            identity = flags < 0 ? string.Empty : Text(identityText);
            string address = flags < 0 ? string.Empty : Text(addressText);
            string turn = IceServers.Turn.Replace(",", ", ");
            relayed = flags >= 0 && (flags & RelayedFlag) != 0;
            route = relayed ? "a TURN relay" + (turn.Length != 0 ? $" ({turn})" : string.Empty)
                : address is "" or "[::]:0" ? "no route yet"
                : address;
            return flags >= 0;
        }

        // k_nSteamNetworkConnectionInfoFlags_Relayed: SDR or TURN.
        private const int RelayedFlag = 16;

        public ushort Listen(NetworkListenEndpoint endpoint)
        {
            if (C3GnsNative.Listen(link, BindAddress(endpoint.Address), endpoint.Port, out ushort bound) != 0)
            {
                throw new InvalidOperationException($"c3net could not listen on {endpoint}.");
            }

            return bound;
        }

        // A peer address ("str:...") carries its own fixed port when configured.
        public uint Connect(NetworkConnectEndpoint endpoint)
        {
            if (endpoint.Address.StartsWith(PeerIdentityPrefix, StringComparison.Ordinal)) return ConnectPeer(endpoint.Address);
            uint connection = C3GnsNative.Connect(link, NumericAddress(endpoint.Address), endpoint.Port);
            if (connection == 0)
            {
                throw new InvalidOperationException($"c3net could not connect to {endpoint}.");
            }

            outgoingPaths.Add(connection, "direct");
            return connection;
        }

        public bool Send(uint connection, int lane, bool reliable, byte[] data, int length)
        {
            if (length > MaximumMessageBytes)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(length), $"A {length}-byte message exceeds the {MaximumMessageBytes}-byte limit.");
            }

            int flags = reliable ? C3GnsNative.SendReliable : C3GnsNative.SendUnreliable | C3GnsNative.SendNoNagle;
            return C3GnsNative.Send(NativeConnection(connection), lane, flags, data, length) == C3GnsNative.ResultOk;
        }

        public void Flush(uint connection) => C3GnsNative.Flush(NativeConnection(connection));

        public bool SetSendRate(uint connection, int minBytesPerSecond, int maxBytesPerSecond) =>
            C3GnsNative.SetSendRate(NativeConnection(connection), minBytesPerSecond, maxBytesPerSecond) == 0;

        public void Close(uint connection, bool linger)
        {
            C3GnsNative.Close(NativeConnection(connection), 0, linger ? 1 : 0);
            directAttempts.Remove(connection);
            outgoingPaths.Remove(connection);
            Forget(NativeConnection(connection));
            if (replacements.Remove(connection, out uint replacement))
            {
                originals.Remove(replacement);
                abandoned.Add(replacement);
            }
        }

        private void Forget(uint nativeConnection)
        {
            reported.Remove(nativeConnection);
            for (int index = early.Count - 1; index >= 0; index--)
            {
                if (early[index].Connection != nativeConnection) continue;
                earlyBytes -= early[index].Bytes.Length;
                early.RemoveAt(index);
            }
        }

        private uint NativeConnection(uint connection) => replacements.GetValueOrDefault(connection, connection);
        private uint OriginalConnection(uint connection) => originals.GetValueOrDefault(connection, connection);

        private void FallBack(uint connection, List<C3LinkEvent> polled)
        {
            string identity = directAttempts[connection].Identity;
            directAttempts.Remove(connection);
            C3GnsNative.Close(connection, 0, 0);
            abandoned.Add(connection);
            Forget(connection);
            Debug.Log($"C3 connection to {identity}: {(relayOnly ? "the relay does not answer" : "fixed UDP port unreachable")}; trying ICE/relay.");
            // One failure is enough: the next connection does not wait for it.
            if (relayOnly) PreferRelay = false;
            relayOnly = false;
            uint replacement = C3GnsNative.ConnectPeer(link, identity);
            if (replacement == 0)
            {
                outgoingPaths.Remove(connection);
                polled.Add(new C3LinkEvent(connection, C3LinkEventKind.Closed, "Could not start ICE fallback."));
                return;
            }
            replacements.Add(connection, replacement);
            originals.Add(replacement, connection);
            outgoingPaths[connection] = "ICE direct";
        }

        public void Poll(List<C3LinkEvent> polled)
        {
            PumpSignals();
            int count = C3GnsNative.Poll(link, events, EventCapacity);
            for (int index = 0; index < count; index++)
            {
                int offset = index * C3GnsNative.EventBytes;
                uint nativeConnection = BitConverter.ToUInt32(events, offset);
                if (abandoned.Contains(nativeConnection)) continue;
                uint connection = OriginalConnection(nativeConnection);
                int kind = BitConverter.ToInt32(events, offset + 4);
                if (directAttempts.TryGetValue(connection, out var attempt))
                {
                    if (kind == C3GnsNative.EventClosed ||
                        (kind == C3GnsNative.EventConnected &&
                         (!TryGetRoute(connection, out string identity, out _) || identity != attempt.Identity)))
                    {
                        FallBack(connection, polled);
                        continue;
                    }
                    directAttempts.Remove(connection);
                }
                if (kind == C3GnsNative.EventConnected && outgoingPaths.TryGetValue(connection, out string path))
                {
                    TryGetRoute(connection, out string identity, out string route, out bool relayed);
                    if (relayed) path = "relay";
                    Debug.Log($"C3 connection {ProcessIdentity} to {identity}: {path} via {route}.");
                }
                int endReason = BitConverter.ToInt32(events, offset + 8);
                string reason = string.Empty;
                if (kind == C3GnsNative.EventClosed)
                {
                    int length = Array.IndexOf(events, (byte)0, offset + 12, 128) - (offset + 12);
                    reason = Encoding.UTF8.GetString(events, offset + 12, length < 0 ? 128 : length);
                    reason = reason.Length == 0
                        ? endReason.ToString(CultureInfo.InvariantCulture)
                        : $"{reason} ({endReason.ToString(CultureInfo.InvariantCulture)})";
                }

                reported.Add(nativeConnection);
                polled.Add(new C3LinkEvent(
                    connection,
                    kind == C3GnsNative.EventConnected ? C3LinkEventKind.Connected : C3LinkEventKind.Closed,
                    reason));
            }

            if (directAttempts.Count > 0)
            {
                long now = Stopwatch.GetTimestamp();
                foreach (var attempt in new List<KeyValuePair<uint, (string Identity, long Started, TimeSpan Timeout)>>(directAttempts))
                    if (now - attempt.Value.Started >= attempt.Value.Timeout.TotalSeconds * Stopwatch.Frequency)
                        FallBack(attempt.Key, polled);
            }

            int line;
            while ((line = C3GnsNative.NextLog(logLine, logLine.Length)) > 0)
            {
                Debug.Log($"GameNetworkingSockets: {Encoding.UTF8.GetString(logLine, 0, Math.Min(line, logLine.Length - 1))}");
            }
        }

        public void Receive(List<C3LinkMessage> messages)
        {
            int offset = 0;
            DeliverEarly(messages, ref offset);
            while (true)
            {
                int count = C3GnsNative.Receive(link, received, offset, received.Length, out int end, out int required);
                if (count == 0 && required > 0)
                {
                    // The next message does not fit after what is received.
                    Array.Resize(ref received, Math.Max(received.Length * 2, offset + required));
                    continue;
                }

                for (int index = 0; index < count; index++)
                {
                    uint nativeConnection = BitConverter.ToUInt32(received, offset);
                    int lane = BitConverter.ToInt32(received, offset + 4);
                    int length = BitConverter.ToInt32(received, offset + 8);
                    if (reported.Contains(nativeConnection))
                        messages.Add(new C3LinkMessage(OriginalConnection(nativeConnection), lane, offset + C3GnsNative.MessageHeaderBytes, length));
                    else if (!abandoned.Contains(nativeConnection))
                        Hold(nativeConnection, lane, offset + C3GnsNative.MessageHeaderBytes, length);
                    offset += C3GnsNative.MessageHeaderBytes + length;
                }

                if (count == 0 || offset != end) break;
            }
        }

        // At most what the library itself would buffer for a connection.
        private void Hold(uint nativeConnection, int lane, int offset, int length)
        {
            if (earlyBytes + length > RecvBufferBytes || early.Count >= RecvBufferMessages) return;
            earlyBytes += length;
            early.Add((nativeConnection, lane, received.AsSpan(offset, length).ToArray()));
        }

        // The held messages of connections reported since, first and in order.
        private void DeliverEarly(List<C3LinkMessage> messages, ref int offset)
        {
            int kept = 0;
            for (int index = 0; index < early.Count; index++)
            {
                (uint nativeConnection, int lane, byte[] bytes) = early[index];
                if (!reported.Contains(nativeConnection))
                {
                    early[kept++] = early[index];
                    continue;
                }

                if (offset + bytes.Length > received.Length)
                    Array.Resize(ref received, Math.Max(received.Length * 2, offset + bytes.Length));
                bytes.CopyTo(received, offset);
                messages.Add(new C3LinkMessage(OriginalConnection(nativeConnection), lane, offset, bytes.Length));
                offset += bytes.Length;
                earlyBytes -= bytes.Length;
            }

            early.RemoveRange(kept, early.Count - kept);
        }

        public ReadOnlySpan<byte> Bytes(in C3LinkMessage message) =>
            new(received, message.Offset, message.Length);

        public bool TryGetStats(uint connection, out C3LinkStats stats)
        {
            stats = default;
            if (C3GnsNative.GetStats(NativeConnection(connection), out C3GnsNative.Stats native) != 0)
            {
                return false;
            }

            stats = new C3LinkStats
            {
                PingMilliseconds = native.PingMilliseconds,
                QualityLocal = native.QualityLocal,
                QualityRemote = native.QualityRemote,
                OutBytesPerSecond = native.OutBytesPerSecond,
                InBytesPerSecond = native.InBytesPerSecond,
                OutPacketsPerSecond = native.OutPacketsPerSecond,
                InPacketsPerSecond = native.InPacketsPerSecond,
                SendRateBytesPerSecond = native.SendRateBytesPerSecond,
                PendingReliableBytes = native.PendingReliable,
                PendingUnreliableBytes = native.PendingUnreliable,
                SentUnackedReliableBytes = native.SentUnackedReliable,
                QueueTimeMicroseconds = native.QueueTimeMicroseconds
            };
            return true;
        }

        public void Dispose()
        {
            if (link == 0)
            {
                return;
            }

            if (peerListener == this) peerListener = null;

            C3GnsNative.LinkDestroy(link);
            link = 0;
            Release();
        }

        private static void Acquire()
        {
            if (users > 0)
            {
                users++;
                return;
            }

            // Before the library starts: a bad -c3-net-fake leaves nothing started.
            C3NetConditions conditions = fakeConditions ??=
                configured?.Dev.NetFake is { Count: > 0 } fake ? C3NetConditions.Parse(fake) : C3NetConditions.None;
            byte[] error = new byte[512];
            if (C3GnsNative.Init(error, error.Length) != 0)
            {
                int length = Array.IndexOf(error, (byte)0);
                throw new InvalidOperationException(
                    $"GameNetworkingSockets failed to start: {Encoding.UTF8.GetString(error, 0, Math.Max(0, length))}");
            }

            try
            {
                C3GnsNative.SetIce(
                    configured?.Server.Stun is { Length: > 0 } stun ? stun : DefaultStunServers,
                    string.Empty, string.Empty, string.Empty);
                // The reliable data a receiver holds past a lost packet: the
                // default 1 MiB is a fraction of a second on a lossy relay,
                // and past it every later packet is dropped.
                C3GnsNative.SetConfig(C3GnsNative.ConfigRecvBufferSize, RecvBufferBytes);
                // Past the default thousand messages every later one is
                // dropped, an unreliable one for good: a joiner that loads
                // for a second gets a tick's datagram window and more, so the
                // byte limit above bounds the queue instead.
                C3GnsNative.SetConfig(C3GnsNative.ConfigRecvBufferMessages, RecvBufferMessages);
                // Always: the library keeps global values from one start to the next.
                conditions.Apply();
            }
            catch
            {
                C3GnsNative.Shutdown();
                throw;
            }

            users = 1;
            if (!conditions.IsNone) Debug.Log($"c3net: simulated network {conditions}.");
        }

        private static void Release()
        {
            if (--users == 0)
            {
                C3GnsNative.Shutdown();
            }
        }

        public const string PeerIdentityPrefix = "str:";

        // Takes in what peers sent (a connection request for the listening
        // link) and hands on what this link's connections have to send.
        private void PumpSignals()
        {
            while (signals.TryTakeIncoming(out byte[] incoming))
            {
                if (relayOnly) KeepRelayCandidates(incoming);
                int target = peerListener?.link ?? link;
                C3GnsNative.SignalReceived(target, incoming, incoming.Length);
            }

            int length;
            while ((length = C3GnsNative.NextSignal(link, signalPeer, signalPeer.Length, signal, signal.Length)) != 0)
            {
                if (length < 0)
                {
                    signal = new byte[-length];
                    continue;
                }

                signals.Send(Text(signalPeer), signal.AsSpan(0, length).ToArray());
            }
        }

        // A NUL-terminated UTF-8 string.
        private static string Text(byte[] text)
        {
            int length = Array.IndexOf(text, (byte)0);
            return Encoding.UTF8.GetString(text, 0, length < 0 ? text.Length : length);
        }

        // Every interface is the empty address (both IPv4 and IPv6).
        private static string BindAddress(string address) =>
            IPAddress.TryParse(address, out IPAddress parsed) &&
            (parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any))
                ? string.Empty
                : NumericAddress(address);

        private static string NumericAddress(string address)
        {
            if (!IPAddress.TryParse(address, out IPAddress parsed))
            {
                throw new ArgumentException("c3net requires a numeric address.", nameof(address));
            }

            return parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? $"[{parsed}]"
                : parsed.ToString();
        }
    }
}
