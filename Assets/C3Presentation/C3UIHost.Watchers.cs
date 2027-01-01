// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3UI.Screens.UnitControl;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // Who watches the match, for its players and its watchers alike: a line
    // under the build that names them, and a word in the log as one comes or
    // goes. The hold-Tab overlay lists them with their delay.
    public sealed partial class C3UIHost
    {
        // Names past these are counted.
        private const int NamedWatchers = 4;
        private double watchersShownAt;
        private C3ClientSession? watchedClient;
        // The watchers of the broadcast told of already, by id; null until
        // the match's first look, which tells of nobody.
        private Dictionary<uint, string>? watchersTold;

        private void UpdateWatchers()
        {
            if (Time.realtimeSinceStartupAsDouble - watchersShownAt < 0.5) return;
            watchersShownAt = Time.realtimeSinceStartupAsDouble;
            C3ClientSession? client = MatchClient() ??
                (session.Match.Current is ReplayMatch { IsLiveSpectator: true } watch ? watch.Client : null);
            if (client != watchedClient)
            {
                watchedClient = client;
                watchersTold = null;
            }
            if (MatchHud() is not { } hud) return;
            if (client == null)
            {
                hud.SetWatchers(null);
                return;
            }

            var names = new List<string>();
            foreach (C3RosterPlayer player in client.Roster.Players)
                if (player.Controls.IsEmpty && player.Connected) names.Add(Shown(player.Name));
            var now = new Dictionary<uint, string>();
            foreach (C3MatchWatcher watcher in client.Players.Watchers)
            {
                string name = Shown(watcher.Name);
                names.Add(name);
                now[watcher.Id] = name;
            }

            hud.SetWatchers(names.Count == 0 ? null : WatchersLine(names));
            if (watchersTold is { } told)
            {
                foreach ((uint id, string name) in now)
                    if (!told.ContainsKey(id))
                        Tell(session.Text.Key("ui.match.watcher_joined", "%name% is watching the match."), name);
                foreach ((uint id, string name) in told)
                    if (!now.ContainsKey(id))
                        Tell(session.Text.Key("ui.match.watcher_left", "%name% stopped watching."), name);
            }
            watchersTold = now;

            string Shown(string name) => session.Text.StreamerNames.Display(name, process.Settings.Current);
            void Tell(string text, string name) => hud.Notify(text.Replace("%name%", name), C3NotificationKind.Notice);
        }

        private string WatchersLine(List<string> names)
        {
            string list = names.Count <= NamedWatchers
                ? string.Join(", ", names)
                : string.Join(", ", names.GetRange(0, NamedWatchers)) + " " +
                    session.Text.Key("ui.match.watchers_more", "and %count% more")
                        .Replace("%count%", (names.Count - NamedWatchers).ToString());
            return session.Text.Key("ui.match.watchers", "Watching: %names%").Replace("%names%", list);
        }
    }
}
