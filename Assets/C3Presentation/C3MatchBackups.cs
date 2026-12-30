// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3UI.Localization;
using C3World;
using Debug = UnityEngine.Debug;

namespace C3Presentation
{
    // What a room list says of a match's room (IC3RoomConnector.Standing).
    internal readonly struct C3MatchRoomStanding
    {
        public C3MatchRoomStanding(bool hostGone, string? continuedIn = null, string continuedBy = "", bool password = false)
        {
            HostGone = hostGone;
            ContinuedIn = continuedIn;
            ContinuedBy = continuedBy;
            Password = password;
        }

        // The list no longer has the room, or the room waits for its host:
        // the match server's computer is not on the network.
        public bool HostGone { get; }

        // The open room another player goes on with the match in, from its
        // copy: its key, its host and whether it asks for a password.
        public string? ContinuedIn { get; }
        public string ContinuedBy { get; }
        public bool Password { get; }
    }

    // A match file only good to go on from, as it stood at Seconds of the match.
    internal sealed class C3MatchCopy
    {
        public C3MatchCopy(string room, string path, double seconds, bool first)
        {
            First = first;
            Room = room;
            Path = path;
            Seconds = seconds;
        }

        // The coordinator room the match was played in.
        public string Room { get; }
        public string Path { get; }
        public double Seconds { get; }
        // Made as the first of the match's keepers (C3MatchBackups.KeepersOf);
        // false for one an earlier process left, which does not say.
        public bool First { get; }
    }

    // What a player may do about a match its host's computer took along.
    internal sealed class C3Handover
    {
        public C3Handover(string text, C3MatchCopy? copy = null, C3MatchRoomStanding? entered = null)
        {
            Text = text;
            Copy = copy;
            Entered = entered;
        }

        // What the paper says.
        public string Text { get; }
        // This player goes on from its copy.
        public C3MatchCopy? Copy { get; }
        // This player joins the room the match goes on in.
        public C3MatchRoomStanding? Entered { get; }
        // Else there is nothing to press yet.
        public bool Offers => Copy != null || Entered != null;
    }

    // The match server runs on the host's computer: with it an online match
    // would be gone. So two of the other players keep a small copy of it
    // (C3RemoteSaveClient.BackupAsync), taken anew every few minutes while
    // it plays, and may go on from that copy on their own computer once the
    // host's is gone: the first one at once, the second one a little later
    // (C3Rejoin.ReserveTurn), so the match does not go on in two rooms. The
    // others find the room (C3MatchRoomStanding).
    public sealed class C3MatchBackups
    {
        // The first copy comes this long after the match is on the screen,
        // the next ones this long after the last, or after a try that failed.
        private static readonly TimeSpan First = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan Every = TimeSpan.FromSeconds(120);
        private static readonly TimeSpan Again = TimeSpan.FromSeconds(30);
        // The second keeper copies this much later than the first: the match
        // server takes one copy at a time, and one of the two is younger.
        private static readonly TimeSpan Between = TimeSpan.FromSeconds(60);
        private const int Keepers = 2;
        // A match that stood still since the last copy needs no other.
        private const double PlayedOnSeconds = 15;
        // Beside a copy: the name and the password of its match's room.
        private const string RoomExtension = ".room";
        // Copies of matches nobody went back to go after this long.
        private static readonly TimeSpan Kept = TimeSpan.FromDays(1);

        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly C3MatchRuntime match;
        private readonly C3Rejoins rejoins;
        private readonly C3MatchSaves saves;
        private readonly CancellationToken lifetime;

        private RemoteClientMatch? watched;
        // This player's place among the match's keepers so far; -1 for none.
        private int place;
        private long nextAt;
        private bool copying;
        // The last copy made or found on the disk.
        private C3MatchCopy? copy;
        // The room of the last match and how it was entered.
        private (string Room, string GameName, string Password)? entered;

        internal C3MatchBackups(C3Process process, C3UiText text, C3MatchRuntime match, C3Rejoins rejoins,
            C3MatchSaves saves, CancellationToken lifetime)
        {
            this.process = process;
            this.text = text;
            this.match = match;
            this.rejoins = rejoins;
            this.saves = saves;
            this.lifetime = lifetime;
        }

        private string Folder => Path.Combine(process.UserData.Cache, "Backups");

        private string PathOf(string room) => FileOf(room, C3MatchContainer.Extension);

        private string FileOf(string room, string extension) =>
            Path.Combine(Folder, string.Concat(room.Where(char.IsLetterOrDigit)) + extension);

        // A match starts from this room: a room that goes on with the match
        // has its name and password, also after a restart, so a closed room
        // never comes back open.
        internal void Started(string? room, string gameName, string password)
        {
            if (string.IsNullOrEmpty(room)) return;
            entered = (room!, gameName, password);
            try
            {
                string file = FileOf(room!, RoomExtension);
                Prepare(Folder, file);
                File.WriteAllLines(file, new[] { gameName, password });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 could not note the room of the match: {exception.Message}");
            }
        }

        internal (string GameName, string Password)? RoomOf(string room)
        {
            if (entered is { } known && known.Room == room) return (known.GameName, known.Password);
            try
            {
                string file = FileOf(room, RoomExtension);
                if (File.Exists(file) && File.ReadAllLines(file) is { Length: 2 } lines) return (lines[0], lines[1]);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 could not read the room of the match: {exception.Message}");
            }
            return null;
        }

        // The players who keep a copy, in the order they may go on from it:
        // the first ones in the roster who play on, are connected and are
        // not the host, whose computer it would be lost with. Every client
        // picks the same ones. None for a hosted room's match, whose server
        // is nobody's.
        internal static List<int> KeepersOf(C3RosterView roster, IReadOnlyList<C3PlayerResultEntry> results)
        {
            var keepers = new List<int>();
            for (int index = 0; !roster.Hosted && index < roster.Players.Count && keepers.Count < Keepers; index++)
            {
                C3RosterPlayer player = roster.Players[index];
                if (player.Kind == C3PlayerKind.Human && !player.IsHost && player.Connected && player.Loaded &&
                    !player.Controls.IsEmpty &&
                    C3PlayerResults.Of(results, player.Controls.Primary) == C3PlayerResult.Playing) keepers.Add(index);
            }
            return keepers;
        }

        // Every frame. transitioning: a launch is under way.
        internal void Update(bool transitioning)
        {
            if (transitioning || copying) return;
            if (match.Current is not RemoteClientMatch current || current != rejoins.RememberedMatch ||
                rejoins.Remembering is not { IsOnline: true } remembered)
            {
                watched = null;
                return;
            }

            long now = Stopwatch.GetTimestamp();
            if (watched != current)
            {
                watched = current;
                nextAt = now + Ticks(First);
                place = -1;
            }
            if (now < nextAt) return;
            nextAt = now + Ticks(Again);
            C3MatchPlayersClient players = current.Client.Players;
            if (players.MatchDecided)
            {
                Delete(remembered.Room);
                nextAt = long.MaxValue;
                return;
            }
            if (current.Client.Control.WaitingForPlayers || players.Player is not int player) return;
            int before = place;
            place = KeepersOf(current.Client.Roster, players.Results).IndexOf(player);
            if (place > 0 && before <= 0)
            {
                nextAt = now + Ticks(Between);
                return;
            }
            if (place < 0 ||
                saves.AccessOf(current) != C3SaveAccess.Remote || current.Client.RemoteSave.Saving) return;
            double seconds = C3MatchSave.GameSeconds(current.Client);
            if (copy is { } last && last.Room == remembered.Room && Math.Abs(seconds - last.Seconds) < PlayedOnSeconds) return;
            _ = CopyAsync(current, remembered.Room, seconds, place == 0);
        }

        private async Task CopyAsync(RemoteClientMatch current, string room, double seconds, bool first)
        {
            copying = true;
            long began = Stopwatch.GetTimestamp();
            try
            {
                string destination = PathOf(room);
                await Task.Run(() => Prepare(Folder, destination));
                (string path, _) = await current.Client.RemoteSave.BackupAsync(destination, lifetime);
                copy = new C3MatchCopy(room, path, seconds, first);
                nextAt = Stopwatch.GetTimestamp() + Ticks(Every);
                Debug.Log(FormattableString.Invariant(
                    $"C3 keeps a copy of the match at {seconds:0} s of it, {(first ? "first" : "second")} keeper: {new FileInfo(path).Length / 1e6:0.0} MB, in {(Stopwatch.GetTimestamp() - began) / (double)Stopwatch.Frequency:0.0} s."));
            }
            catch (OperationCanceledException)
            {
            }
            catch (C3RemoteSaveException failure)
            {
                Debug.Log($"C3 could not copy the match ({failure.Failure}): {failure.Message}");
                nextAt = Stopwatch.GetTimestamp() + Ticks(Again);
            }
            catch (Exception failure)
            {
                Debug.LogException(failure);
                nextAt = Stopwatch.GetTimestamp() + Ticks(Every);
            }
            finally
            {
                copying = false;
            }
        }

        // The folder, without what earlier matches left there.
        private static void Prepare(string folder, string destination)
        {
            Directory.CreateDirectory(folder);
            foreach (FileInfo file in new DirectoryInfo(folder).GetFiles())
            {
                if (file.FullName.StartsWith(destination, StringComparison.OrdinalIgnoreCase) ||
                    DateTime.UtcNow - file.LastWriteTimeUtc < Kept) continue;
                try { file.Delete(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }

        // The match is over for this player: its copy is of no more use.
        internal void Delete(string room)
        {
            if (room.Length == 0) return;
            if (copy?.Room == room) copy = null;
            try
            {
                File.Delete(FileOf(room, RoomExtension));
                string path = PathOf(room);
                if (File.Exists(path)) C3MatchFiles.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 could not delete its copy of a match: {exception.Message}");
            }
        }

        // The copy of the match played in this room, an earlier process's too.
        internal C3MatchCopy? CopyOf(string room)
        {
            if (room.Length == 0) return null;
            string path = PathOf(room);
            if (!File.Exists(path)) return null;
            if (copy?.Room == room) return copy;
            try
            {
                return copy = new C3MatchCopy(room, path, C3MatchContainer.ReadMeta(path, out _).gameSeconds, first: false);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 could not read its copy of a match: {exception.Message}");
                return null;
            }
        }

        // What there is to do while the rejoin does not reach the match:
        // null for nothing but trying on. lost: the dropped match still on
        // the screen, whose roster says who keeps the copy.
        internal C3Handover? Offer(C3Rejoin rejoin, C3Match? lost = null)
        {
            if (!rejoin.Match.IsOnline || rejoin.Abandoned || rejoin.CanRejoin) return null;
            if (rejoin.Standing is { ContinuedIn: not null } found)
                return new C3Handover(text.Key("ui.handover.found",
                        "%name% goes on with this match in a room of their own. Join it to take your seat back.")
                    .Replace("%name%", Shown(found.ContinuedBy)), entered: found);

            string room = rejoin.Match.Room;
            C3MatchCopy? kept = CopyOf(room);
            C3ClientSession? client = (lost as RemoteClientMatch)?.Client;
            List<int> keepers = client != null ? KeepersOf(client.Roster, client.Players.Results) : new List<int>();
            string others = string.Join(", ", keepers.Where(index => index != client!.Players.Player)
                .Select(index => Shown(client!.Roster.Players[index].Name)));
            // Nobody comes before the only keeper of a copy.
            bool first = keepers.Count > 0 && client!.Players.Player is int self
                ? keepers.IndexOf(self) == 0 || others.Length == 0
                : kept is { First: true };
            if (!rejoin.HostLost)
                // Off line, this player's own network is what is gone; a host
                // whose match server stopped is there to resume it.
                return rejoin is { Standing: not null, HostStopped: false } && lost != null && (kept != null || others.Length != 0)
                    ? new C3Handover(text.Key("ui.handover.soon",
                        "If the host's computer does not come back within two minutes, the match can go on from a copy. Keep this window open."))
                    : null;
            if (kept != null && !first && !rejoin.ReserveTurn)
                return new C3Handover(text.Key("ui.handover.reserve",
                    "The host's computer is gone. Another player may go on with this match from a copy first. If the match does not go on within a minute, the button for it shows here."));
            if (kept != null)
                return new C3Handover(text.Key("ui.handover.offer",
                        "The host's computer is gone. You have a copy of this match at %time%: it can go on from there on your computer, and the others join you.")
                    .Replace("%time%", TimeOf(kept.Seconds)), kept);
            return others.Length != 0
                ? new C3Handover(text.Key("ui.handover.wait",
                        "The host's computer is gone. Copies of this match are kept by: %name%. Once the match goes on, the button to join it shows here.")
                    .Replace("%name%", others))
                : null;
        }

        private string Shown(string name) => text.StreamerNames.Display(name, process.Settings.Current) ?? name;

        internal static string TimeOf(double seconds)
        {
            long whole = Math.Max(0, (long)seconds);
            return whole >= 3600
                ? FormattableString.Invariant($"{whole / 3600}:{whole / 60 % 60:00}:{whole % 60:00}")
                : FormattableString.Invariant($"{whole / 60}:{whole % 60:00}");
        }

        private static long Ticks(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);
    }
}
