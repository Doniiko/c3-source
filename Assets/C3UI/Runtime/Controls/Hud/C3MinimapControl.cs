// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Screens.UnitControl;
using C3Objects;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    [UxmlElement]
    public partial class C3MinimapControl : VisualElement
    {
        private readonly C3Image content;
        private readonly Label status;
        private readonly Label fps;
        private readonly Label ping;
        private readonly VisualElement tick = new() { name = "minimap-tick", pickingMode = PickingMode.Ignore };
        private readonly Label peace;
        private readonly Label timeLeft;
        private readonly VisualElement players;
        private readonly VisualElement header;
        private readonly VisualElement unteamed = new() { pickingMode = PickingMode.Ignore };

        // Up to this many countries are listed as in the original; more would
        // cover the world, so the list folds to a line of counts and the
        // player's own row, and a click on the line opens it.
        public const int FoldPast = 8;
        private readonly VisualElement summary = new() { name = "minimap-players-summary" };
        private readonly FoldArrow summaryArrow = new();
        private readonly Label summaryText = new() { enableRichText = false, pickingMode = PickingMode.Ignore };
        private bool folded = true;

        public C3MinimapControl()
        {
            AddToClassList("c3-minimap-area");
            pickingMode = PickingMode.Ignore;
            // The readouts over the map never take a click from the world under them.
            header = new VisualElement { pickingMode = PickingMode.Ignore };
            header.AddToClassList("c3-minimap-header");
            players = new VisualElement { pickingMode = PickingMode.Ignore };
            players.AddToClassList("c3-minimap-players");
            summary.AddToClassList("c3-minimap-summary");
            summary.Add(summaryArrow);
            summary.Add(summaryText);
            summary.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.button != 0) return;
                PlayersFolded = !PlayersFolded;
                PlayersFoldToggled?.Invoke(PlayersFolded);
            });
            summary.style.display = DisplayStyle.None;
            header.Add(summary);
            header.Add(players);
            unteamed.AddToClassList("c3-minimap-unteamed");
            // The chat's /fps and /ping readouts follow the game time on its line.
            var statusRow = new C3Flex { Direction = C3FlexDirection.Row, pickingMode = PickingMode.Ignore };
            status = StatusLabel("minimap-time");
            fps = StatusLabel("minimap-fps");
            ping = StatusLabel("minimap-ping");
            statusRow.Add(status);
            statusRow.Add(fps);
            statusRow.Add(ping);
            header.Add(statusRow);
            for (int row = 0; row < 7; row++) tick.Add(StatusLabel("minimap-tick-" + row));
            header.Add(tick);
            peace = new Label { name = "minimap-peace", pickingMode = PickingMode.Ignore };
            peace.AddToClassList("c3-minimap-status");
            header.Add(peace);
            timeLeft = new Label { name = "minimap-time-left", pickingMode = PickingMode.Ignore };
            timeLeft.AddToClassList("c3-minimap-status");
            header.Add(timeLeft);
            Add(header);

            var frame = new C3Image
            {
                Source = "hud-material://minimap.background",
                BackgroundSize = C3BackgroundSize.Native
            };
            frame.AddToClassList("c3-minimap-frame");
            content = new C3Image();
            content.style.display = DisplayStyle.None;
            content.AddToClassList("c3-fill");
            // As in the original, strips in the player's key colour edge the map.
            ownColor.AddToClassList("c3-minimap-own-color");
            frame.Add(ownColor);
            MapSurface = new VisualElement { pickingMode = PickingMode.Ignore };
            MapSurface.AddToClassList("c3-minimap-content");
            MapSurface.Add(content);
            frame.Add(MapSurface);
            Add(frame);
            UpdateHeaderLayout();
        }

        public VisualElement MapSurface { get; }

        private readonly VisualElement ownColor = new() { pickingMode = PickingMode.Ignore };

        // The key colour of the country this client plays; none for a spectator.
        public Color? OwnColor
        {
            set
            {
                ownColor.style.display = value.HasValue ? DisplayStyle.Flex : DisplayStyle.None;
                if (value is { } color) ownColor.style.borderLeftColor = ownColor.style.borderRightColor =
                    ownColor.style.borderTopColor = ownColor.style.borderBottomColor = color;
            }
        }

        /// <summary>A long list shows its counts and the player's own row alone.</summary>
        public bool PlayersFolded
        {
            get => folded;
            set
            {
                folded = value;
                ShowFold();
            }
        }

        // The player folded or opened the list.
        public event Action<bool>? PlayersFoldToggled;

        private void ShowFold()
        {
            bool foldable = shown.Length > FoldPast;
            summary.style.display = foldable ? DisplayStyle.Flex : DisplayStyle.None;
            players.EnableInClassList("c3-minimap-players-folded", foldable && folded);
            summaryArrow.Open = !folded;
            summary.tooltip = folded
                ? C3UiText.KeyOf(this, "ui.minimap.players.open", "Click to show every player")
                : C3UiText.KeyOf(this, "ui.minimap.players.fold", "Click to fold the list");
        }

        // Those still in the match: the player's allies and rivals, or
        // everyone for a spectator, and how many of them bots play.
        private string Counts(IReadOnlyList<C3MinimapPlayer> entries, int? ownColor)
        {
            C3MinimapPlayer? own = null;
            foreach (C3MinimapPlayer player in entries)
                if (player.ColorIndex - 1 == ownColor) own = player;
            int all = 0, allies = 0, bots = 0;
            foreach (C3MinimapPlayer player in entries)
            {
                if (player.Defeated || player.Slot == own?.Slot) continue;
                all++;
                if (player.Bot != null) bots++;
                if (own is { Team: not 0 } mine && player.Team == mine.Team) allies++;
            }
            var parts = new List<string>();
            if (own == null) parts.Add(Count("ui.minimap.players.all", "Players %count%", all));
            else
            {
                if (own.Value.Team != 0) parts.Add(Count("ui.minimap.players.allies", "Allies %count%", allies));
                parts.Add(Count("ui.minimap.players.rivals", "Enemies %count%", all - allies));
            }
            if (bots > 0) parts.Add(Count("ui.minimap.players.bots", "Bots %count%", bots));
            return string.Join(ReadoutSeparator, parts);

            string Count(string key, string fallback, int count) =>
                C3UiText.KeyOf(this, key, fallback).Replace("%count%", count.ToString());
        }

        public bool Winter
        {
            get => ClassListContains("c3-minimap-winter");
            set => EnableInClassList("c3-minimap-winter", value);
        }
        public string Status
        {
            get => status.text;
            set
            {
                status.text = value;
                UpdateHeaderLayout();
            }
        }

        // Null hides a readout; a shown one follows the game time after a bullet.
        public void SetReadouts(string? framesPerSecond, string? roundTrip, string? tickStatistics = null)
        {
            fps.text = framesPerSecond == null ? string.Empty : ReadoutSeparator + framesPerSecond;
            ping.text = roundTrip == null ? string.Empty : ReadoutSeparator + roundTrip;
            string[] rows = tickStatistics?.Split('\n') ?? Array.Empty<string>();
            for (int row = 0; row < tick.childCount; row++)
            {
                var label = (Label)tick[row];
                label.text = row < rows.Length ? rows[row] : string.Empty;
                ShowWhenSet(label);
            }
            tick.style.display = tickStatistics == null ? DisplayStyle.None : DisplayStyle.Flex;
            UpdateHeaderLayout();
        }

        // No-break spaces: a label drops a leading plain space.
        internal const string ReadoutSeparator = " · ";

        private static Label StatusLabel(string name)
        {
            var label = new Label { name = name, pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-minimap-status");
            return label;
        }

        // palette: the match's own player colours; the menu's when null.
        // What the list shows now, by slot, with the labels its scores are in:
        // scores change many times a second, the rest of a row hardly ever.
        private C3MinimapPlayer[] shown = Array.Empty<C3MinimapPlayer>();
        private readonly Dictionary<uint, Label> scoreLabels = new();
        private readonly List<(Label Label, C3MinimapPlayer[] Members)> teamScores = new();
        private IReadOnlyList<Color>? shownPalette;
        private IReadOnlyList<string>? shownPaletteNames;

        /// <summary>
        /// Writes new scores into the rows shown; false when anything but a
        /// score changed, and the list has to be made anew.
        /// </summary>
        public bool TrySetScores(IReadOnlyList<C3MinimapPlayer> entries, IReadOnlyList<Color>? palette = null,
            IReadOnlyList<string>? paletteNames = null)
        {
            if (shown.Length == 0 || entries.Count != shown.Length || !ReferenceEquals(palette, shownPalette) ||
                !ReferenceEquals(paletteNames, shownPaletteNames)) return false;
            var scores = new Dictionary<uint, int?>(entries.Count);
            foreach (C3MinimapPlayer entry in entries)
            {
                int at = Array.FindIndex(shown, player => player.Slot == entry.Slot);
                if (at < 0 || !shown[at].SameButScore(entry) || !scores.TryAdd(entry.Slot, entry.Score)) return false;
            }
            for (int index = 0; index < shown.Length; index++)
            {
                C3MinimapPlayer player = shown[index];
                if (scores[player.Slot] is not { } score || score == player.Score) continue;
                shown[index] = player.WithScore(score);
                if (scoreLabels.TryGetValue(player.Slot, out Label label)) SetText(label, ScoreText(score));
            }
            foreach ((Label label, C3MinimapPlayer[] members) in teamScores)
            {
                decimal total = 0;
                foreach (C3MinimapPlayer member in members) total += scores[member.Slot] ?? 0;
                SetText(label, C3HudScore.Format(total / members.Length));
            }
            return true;
        }

        private static void SetText(Label label, string text)
        {
            if (label.text != text) label.text = text;
        }

        private static string ScoreText(int score) => " : " + C3HudScore.Format(score);

        public void SetPlayers(C3Runtime.C3Process process, IReadOnlyList<C3MinimapPlayer> entries,
            IReadOnlyList<Color>? palette = null, IReadOnlyList<string>? paletteNames = null, int? ownColor = null)
        {
            ClearPlayers();
            bool extendedKeyColors = GetFirstAncestorOfType<C3ControlsRoot>()?.AssetProvider?.Catalog.HasExtendedKeyColors == true;
            var ordered = entries.OrderBy(player => player.Slot).ToArray();
            shown = ordered;
            (shownPalette, shownPaletteNames) = (palette, paletteNames);
            var teams = ordered.Where(player => player.Team != 0).GroupBy(player => player.Team)
                .Where(group => group.Count() > 1).OrderBy(group => group.Key).ToArray();
            var grouped = teams.Select(group => group.Key).ToHashSet();
            foreach (var team in teams)
            {
                var members = team.ToArray();
                var group = new VisualElement { pickingMode = PickingMode.Ignore };
                group.AddToClassList("c3-minimap-team");
                decimal total = 0;
                bool scored = true;
                foreach (var member in members)
                {
                    if (member.Score is { } score) total += score;
                    else scored = false;
                }
                var value = new Label(scored ? C3HudScore.Format(total / members.Length) : string.Empty)
                    { pickingMode = PickingMode.Ignore };
                value.AddToClassList("c3-minimap-team-score");
                group.Add(value);
                if (scored) teamScores.Add((value, members));
                group.Add(new TeamBracket(palette != null
                    ? C3PlayerColors.In(palette, members[0].ColorIndex - 1)
                    : C3PlayerColors.Of(process, members[0].ColorIndex - 1)));
                var rows = new VisualElement { pickingMode = PickingMode.Ignore };
                rows.AddToClassList("c3-minimap-team-rows");
                foreach (var player in members) AddPlayer(rows, player, process, extendedKeyColors, palette, paletteNames, ownColor);
                group.Add(rows);
                players.Add(group);
            }
            foreach (var player in ordered)
                if (!grouped.Contains(player.Team)) AddPlayer(unteamed, player, process, extendedKeyColors, palette, paletteNames, ownColor);
            players.Add(unteamed);
            players.Query<Label>(className: "c3-player-score").ForEach(label => scoreLabels[(uint)label.userData] = label);
            players.EnableInClassList("c3-minimap-players-compact", ordered.Length > FoldPast);
            summaryText.text = Counts(ordered, ownColor);
            ShowFold();
            UpdateHeaderLayout();
        }

        private static void AddPlayer(VisualElement parent, C3MinimapPlayer player, C3Runtime.C3Process process, bool extendedKeyColors,
            IReadOnlyList<Color>? palette, IReadOnlyList<string>? paletteNames, int? ownColor)
        {
            VisualElement row = PlayerRow(player, process, C3UiText.Of(parent), extendedKeyColors, palette, paletteNames);
            row.EnableInClassList("c3-minimap-player-own", player.ColorIndex - 1 == ownColor);
            parent.Add(row);
        }

        // A player's line of the score list: colour, name, bot and score.
        public static VisualElement PlayerRow(C3MinimapPlayer player, C3Runtime.C3Process? process = null, C3UiText? text = null,
            bool extendedKeyColors = false, IReadOnlyList<Color>? palette = null, IReadOnlyList<string>? paletteNames = null)
        {
            var row = new VisualElement { pickingMode = PickingMode.Ignore };
            row.AddToClassList("c3-minimap-player");
            // A dropped player still plays: a red name, not grey, tells it
            // apart. An AI country whose bot does not run stays grey.
            row.EnableInClassList("c3-player-inactive", player.Defeated || player.Disconnected && player.Bot != null);
            row.EnableInClassList("c3-player-dropped", player.Disconnected && !player.Defeated && player.Bot == null);
            // Solid dark border rather than icons.keycolor.16, which 16-player mods repurpose for player 16 (white).
            var swatch = new VisualElement();
            // The match's own names: the menu's may need another load.
            if (paletteNames != null) swatch.tooltip = C3UiText.PlayerColorOf(text, paletteNames, player.ColorIndex - 1);
            else if (process != null) swatch.tooltip = C3UiText.PlayerColorOf(text, process, player.ColorIndex - 1);
            swatch.style.backgroundColor = (Color)new Color32(16, 16, 16, 255);
            swatch.AddToClassList("c3-player-swatch");
            swatch.EnableInClassList("c3-player-defeated", player.Defeated);
            swatch.EnableInClassList("c3-player-host", player.Host);
            var color = new C3Image { pickingMode = PickingMode.Ignore };
            bool useSwatchArt = player.ColorIndex <= 14 || process == null || extendedKeyColors && player.ColorIndex <= 17;
            if (useSwatchArt)
            {
                color.Source = "hud-material://icons.keycolor." + player.ColorIndex;
            }
            else
            {
                color.style.backgroundColor = palette != null
                    ? C3PlayerColors.In(palette, player.ColorIndex - 1)
                    : C3PlayerColors.Of(process!, player.ColorIndex - 1);
            }
            color.AddToClassList("c3-player-color");
            swatch.Add(color);
            row.Add(swatch);
            if (player.Relation != C3Relation.None) row.Add(new RelationMark(player.Relation));
            var label = new Label(player.Name) { enableRichText = false, pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-player-name");
            row.Add(label);
            if (player.Bot != null && !string.Equals(player.Bot, player.Name, StringComparison.OrdinalIgnoreCase))
            {
                var bot = new Label(player.Bot) { enableRichText = false, pickingMode = PickingMode.Ignore };
                bot.AddToClassList("c3-player-bot");
                row.Add(bot);
            }
            if (player.Score is { } score)
            {
                var value = new Label(ScoreText(score)) { pickingMode = PickingMode.Ignore, userData = player.Slot };
                value.AddToClassList("c3-player-score");
                row.Add(value);
            }
            return row;
        }

        public void SetPeaceSeconds(int seconds)
        {
            peace.text = seconds > 0
                ? C3UiText.KeyOf(this, "minimap.info.peacetime", "P.t. left") + " " + FormatTime(seconds)
                : string.Empty;
            UpdateHeaderLayout();
        }

        public void SetTimeLeftSeconds(int seconds)
        {
            timeLeft.text = seconds > 0
                ? C3UiText.KeyOf(this, "ui.match.time_left", "Time left") + " " + FormatTime(seconds)
                : string.Empty;
            UpdateHeaderLayout();
        }

        public static string FormatTime(int seconds) =>
            FormattableString.Invariant($"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}");

        public void ClearPlayers()
        {
            players.Clear();
            unteamed.Clear();
            shown = Array.Empty<C3MinimapPlayer>();
            scoreLabels.Clear();
            teamScores.Clear();
            ShowFold();
            UpdateHeaderLayout();
        }

        private void UpdateHeaderLayout()
        {
            ShowWhenSet(status);
            ShowWhenSet(fps);
            ShowWhenSet(ping);
            ShowWhenSet(peace);
            ShowWhenSet(timeLeft);
        }

        private static void ShowWhenSet(Label label) =>
            label.style.display = string.IsNullOrEmpty(label.text) ? DisplayStyle.None : DisplayStyle.Flex;

        // The counts line's arrow: right while the list is folded, down while open.
        private sealed class FoldArrow : VisualElement
        {
            private bool open;

            public FoldArrow()
            {
                pickingMode = PickingMode.Ignore;
                AddToClassList("c3-minimap-summary-arrow");
                generateVisualContent += Draw;
            }

            public bool Open
            {
                set
                {
                    if (open == value) return;
                    open = value;
                    MarkDirtyRepaint();
                }
            }

            private void Draw(MeshGenerationContext context)
            {
                Rect box = contentRect;
                var painter = context.painter2D;
                painter.fillColor = resolvedStyle.color;
                painter.BeginPath();
                painter.MoveTo(new Vector2(box.xMin, box.yMin));
                painter.LineTo(open ? new Vector2(box.xMax, box.yMin) : new Vector2(box.xMax, box.center.y));
                painter.LineTo(open ? new Vector2(box.center.x, box.yMax) : new Vector2(box.xMin, box.yMax));
                painter.ClosePath();
                painter.Fill();
            }
        }

        // A one-pixel brace with a notch at its midpoint marks a team.
        // A circle for the player itself, a triangle for an ally and a cross
        // for an enemy, white: a colour here would read as a country's.
        private sealed class RelationMark : VisualElement
        {
            private readonly C3Relation relation;

            public RelationMark(C3Relation relation)
            {
                this.relation = relation;
                name = "relation-" + relation.ToString().ToLowerInvariant();
                pickingMode = PickingMode.Ignore;
                style.width = style.height = 10;
                style.marginRight = 5;
                style.flexShrink = 0;
                generateVisualContent += Draw;
            }

            private void Draw(MeshGenerationContext context)
            {
                var painter = context.painter2D;
                foreach (bool edge in new[] { true, false })
                {
                    painter.fillColor = painter.strokeColor = edge ? Color.black : Color.white;
                    float grow = edge ? 1 : 0;
                    painter.BeginPath();
                    if (relation == C3Relation.Enemy)
                    {
                        painter.lineWidth = edge ? 4 : 2;
                        painter.MoveTo(new Vector2(2, 2));
                        painter.LineTo(new Vector2(8, 8));
                        painter.MoveTo(new Vector2(8, 2));
                        painter.LineTo(new Vector2(2, 8));
                        painter.Stroke();
                        continue;
                    }
                    if (relation == C3Relation.Own) painter.Arc(new Vector2(5, 5), 3.5f + grow, 0, 360);
                    else
                    {
                        painter.MoveTo(new Vector2(5, 1 - grow));
                        painter.LineTo(new Vector2(9 + grow, 8.5f + grow * .5f));
                        painter.LineTo(new Vector2(1 - grow, 8.5f + grow * .5f));
                        painter.ClosePath();
                    }
                    painter.Fill();
                }
            }
        }

        private sealed class TeamBracket : VisualElement
        {
            public TeamBracket(Color color)
            {
                style.color = color;
                pickingMode = PickingMode.Ignore;
                AddToClassList("c3-minimap-team-bracket");
                generateVisualContent += Draw;
            }

            private void Draw(MeshGenerationContext context)
            {
                var painter = context.painter2D;
                painter.lineWidth = 1;
                DrawBrace(painter, new Vector2(1, 1), Color.black);
                DrawBrace(painter, Vector2.zero, resolvedStyle.color);
            }

            private void DrawBrace(Painter2D painter, Vector2 offset, Color stroke)
            {
                float bottom = contentRect.height - 5;
                float middle = contentRect.height * .5f;
                painter.strokeColor = stroke;
                painter.BeginPath();
                painter.MoveTo(new Vector2(6, 5) + offset);
                painter.LineTo(new Vector2(4, 7) + offset);
                painter.LineTo(new Vector2(4, middle - 3) + offset);
                painter.LineTo(new Vector2(2, middle) + offset);
                painter.LineTo(new Vector2(4, middle + 3) + offset);
                painter.LineTo(new Vector2(4, bottom - 2) + offset);
                painter.LineTo(new Vector2(6, bottom) + offset);
                painter.Stroke();
            }
        }
    }
}
