// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using C3UI.Localization;
using System.Threading;
using System.Threading.Tasks;
using C3Objects;
using C3Runtime;
using C3UI.Controls;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    public readonly struct C3LoadingPlayer
    {
        public C3LoadingPlayer(string name, string nation, int team, int color, string? bot = null, bool ally = false)
        {
            Ally = ally;
            Name = name;
            Bot = bot;
            Nation = nation;
            Team = team;
            Color = color;
        }

        public string Name { get; }
        // The player at this computer, or one of its team.
        public bool Ally { get; }
        // The bot that plays the country (C3UiText.BotLabel), or none.
        public string? Bot { get; }
        // As shown: the player may not know it.
        public string Nation { get; }
        // Zero means no team.
        public int Team { get; }
        public int Color { get; }
    }

    public sealed class C3LoadingScreen : C3Screen
    {
        private static readonly Vector2 DesignSize = new(1920, 1080);
        private CancellationTokenSource? presetCancellation;

        // The share of a load's time spent when a phase finishes
        // (C3LoadProfiler), from a cold Custom Game launch on the child
        // server, whose start takes the first quarter; and the step that
        // follows the phase (ui.loading.step.<step>) where it starts one. A
        // launch that skips a phase jumps past it.
        private static readonly IReadOnlyDictionary<string, (float Share, string? Step)> Milestones =
            new Dictionary<string, (float Share, string? Step)>
        {
            ["catalogs/gameplay data"] = (.29f, "data"),
            ["catalogs/object catalog"] = (.31f, null),
            ["catalogs/build"] = (.33f, "world"),
            ["map/native stream parse"] = (.34f, null),
            ["world/navigation materialization"] = (.35f, null),
            ["world/entity materialization"] = (.36f, null),
            ["world/server materialization"] = (.37f, null),
            ["world/client preparation"] = (.38f, "terrain"),
            ["presentation/terrain"] = (.39f, "objects"),
            ["preload/actor plan"] = (.4f, null),
            ["preload/object preparation"] = (.77f, null),
            ["preload/render catalog"] = (.87f, "effects"),
            ["preload/combat effects and projectiles"] = (.89f, null),
            ["preload/audio pass"] = (.9f, null),
            ["preload/death effects"] = (.92f, "scenery"),
            ["presentation/objects"] = (.94f, null),
            ["presentation/edge world"] = (.96f, "armies"),
            ["presentation/initial replicas"] = (.995f, "graphics"),
            ["presentation/GPU uploads"] = (1f, null)
        };

        // The launch the milestones come from, in seconds.
        private const double ReferenceSeconds = 42.4;

        // The session whose loading screens count this one while it is on a panel.
        private C3SessionUi? attachedTo;
        private readonly C3Image artwork;
        private readonly VisualElement shade;
        private readonly VisualElement layout;
        private readonly VisualElement match;
        private readonly C3Metal allies = new() { name = "allies" };
        private readonly C3Metal opponents = new() { name = "opponents" };
        private readonly Label starts = C3MenuParts.Note("starts-itself", 18);
        private const int MostInColumn = 8;
        // How much larger the match shows, and for how many players it still fits so.
        private const float Enlarged = 1.25f;
        private const int MostEnlarged = 16;
        private readonly VisualElement minimapFrame;
        private readonly VisualElement minimap;
        private readonly Label settings = C3MenuParts.Note("match-settings", 22);
        private readonly Label status;
        private readonly Label percent;
        private readonly VisualElement meter;
        private C3UiScale? uiScale;
        private readonly object progressLock = new();
        private float progress;
        // When progress last moved (Stopwatch timestamp).
        private long reachedAt = Stopwatch.GetTimestamp();
        private float shownProgress = -1;
        // The step the farthest phase reached started, if any; until then
        // the launch's own status.
        private float stepShare = -1;
        private string? step;
        private string statusText = string.Empty;
        private readonly C3UiText text;

        // load: the load whose phases move its progress. hint: the text key
        // of the hint to show; by default one drawn from them all (Hints).
        public C3LoadingScreen(C3UiText text, C3LoadProgress load, string? hint = null)
        {
            this.text = text;
            name = "loading-screen";
            AddToClassList("c3-loading-screen");
            styleSheets.Add(Resources.Load<StyleSheet>("C3LoadingScreen")
                ?? throw new InvalidOperationException("C3LoadingScreen.uss is missing."));
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3LoadingScreen")
                ?? throw new InvalidOperationException("C3LoadingScreen.uxml is missing.");
            template.CloneTree(this);
            artwork = this.Q<C3Image>("artwork");
            artwork.Source = C3Backgrounds.Random();
            artwork.BackgroundSize = C3BackgroundSize.Cover;
            artwork.BackgroundPosition = new Vector2(.5f, .5f);
            shade = this.Q("shade");
            layout = this.Q("layout");
            match = this.Q("match");
            minimapFrame = this.Q("minimap-frame");
            minimap = this.Q("minimap");
            this.Q("roster").RemoveFromHierarchy();
            this.Q("settings").RemoveFromHierarchy();
            foreach (C3Metal side in new[] { allies, opponents })
            {
                side.style.height = 308;
                side.style.flexShrink = 0;
            }
            match.Insert(0, allies);
            match.Add(opponents);
            settings.style.position = Position.Absolute;
            settings.style.left = settings.style.right = 480;
            settings.style.bottom = 1080 - 384;
            settings.style.color = C3MenuParts.Bright;
            // Readable over any picture.
            settings.style.backgroundColor = new Color(0, 0, 0, .5f);
            settings.style.paddingTop = settings.style.paddingBottom = 6;
            layout.Add(settings);
            C3UiText.ApplyKey(starts, "ui.loading.starts_itself", "The match starts by itself once every player has loaded.", text);
            starts.style.position = Position.Absolute;
            starts.style.left = starts.style.right = 0;
            starts.style.top = 1016;
            starts.style.display = DisplayStyle.None;
            layout.Add(starts);
            // The match grows upwards from over the hint.
            match.style.transformOrigin = new TransformOrigin(Length.Percent(50), Length.Percent(100));
            VisualElement tip = this.Q("hint");
            tip.style.left = 460;
            tip.style.width = 1000;
            tip.style.top = 812;
            this.Q("bar").style.height = 16;
            status = this.Q<Label>("stage");
            percent = this.Q<Label>("percent");
            meter = this.Q("meter");
            status.style.fontSize = percent.style.fontSize = 24;
            statusText = text.Key("mods.pleasewait", "Please wait");
            string[] hints = hint != null ? new[] { Hint(text, hint) }.OfType<string>().ToArray() : Hints(text);
            if (hints.Length > 0)
            {
                var label = new Label();
                C3UiText.Literal(label, hints[UnityEngine.Random.Range(0, hints.Length)]);
                label.style.fontSize = 22;
                tip.Add(label);
            }
            ShowProgress();
            style.opacity = 0;
            focusable = true;
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                attachedTo = C3ControlsRoot.SessionOf(this)?.Ui;
                if (attachedTo != null) attachedTo.LoadingScreens++;
                uiScale = C3UiScale.Of(this);
                if (uiScale != null) uiScale.Changed += Arrange;
                load.PhaseFinished += Reach;
                // The art darkens towards the progress bar's text.
                shade.style.backgroundImage = Gradient(1, 64, (_, v) => .8f * (1 - v));
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                presetCancellation?.Cancel();
                if (attachedTo != null) attachedTo.LoadingScreens--;
                attachedTo = null;
                if (uiScale != null) uiScale.Changed -= Arrange;
                uiScale = null;
                load.PhaseFinished -= Reach;
                C3GeneratedObject.Destroy(shade.style.backgroundImage.value.texture);
                shade.style.backgroundImage = StyleKeyword.None;
                foreach (VisualElement content in minimap.Children())
                    (content as IDisposable)?.Dispose();
            });
            RegisterCallback<GeometryChangedEvent>(_ => Arrange());
            RegisterCallback<KeyDownEvent>(evt => evt.StopPropagation());
            schedule.Execute(ShowProgress).Every(50);
        }

        // The hints the screen picks from, in the interface's language with
        // the keys they teach as bound now; a hint about an unbound hotkey
        // is left out.
        public static string[] Hints(C3UiText text) => text.Texts.Hints.Values.SelectMany(keys => keys)
            .Select(key => Hint(text, key)).OfType<string>().ToArray();

        private static string? Hint(C3UiText text, string key) =>
            text.Hotkeys.WithKeys(text.Key(key, string.Empty)) is { Length: > 0 } hint ? hint : null;

        public void SetStatus(string message)
        {
            statusText = message;
            ShowProgress();
        }

        // The text of a load step, also the launch's own first steps.
        public static string Step(C3UiText text, string step) => text.Key($"ui.loading.step.{step}", string.Empty);

        // The match being loaded: its players, settings as (setting, value)
        // and minimap, which the screen disposes as it goes.
        public void ShowMatch(C3Process process, IReadOnlyList<C3LoadingPlayer> shown,
            IEnumerable<(string Setting, string Value)> rows, VisualElement? map)
        {
            presetCancellation?.Cancel();
            // The player's team on one side of the map and everyone else on
            // the other; watching, or alone among its own, just the players.
            List<C3LoadingPlayer> ordered = shown.OrderBy(player => player.Team == 0 ? int.MaxValue : player.Team).ToList();
            List<C3LoadingPlayer> own = ordered.Where(player => player.Ally).ToList(), others = ordered.Where(player => !player.Ally).ToList();
            bool sides = own.Count > 0 && others.Count > 0;
            if (!sides)
            {
                own = ordered.Take((ordered.Count + 1) / 2).ToList();
                others = ordered.Skip(own.Count).ToList();
            }
            allies.Clear();
            opponents.Clear();
            Side(allies, sides ? own.Count > 1 ? "@ui.loading.own_team" : "@ui.loading.you" : "@ui.loading.players", own);
            Side(opponents, sides ? "@ui.loading.opponents" : "@ui.loading.players", others);
            // A side in two columns leaves no room to enlarge.
            float size = shown.Count <= MostEnlarged && own.Count <= MostInColumn && others.Count <= MostInColumn ? Enlarged : 1;
            match.style.scale = new Scale(new Vector2(size, size));
            opponents.style.display = others.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            starts.style.display = shown.Count(player => player.Bot == null) > 1 ? DisplayStyle.Flex : DisplayStyle.None;

            void Side(VisualElement panel, string title, List<C3LoadingPlayer> side)
            {
                panel.Add(new C3SkinHeader { Title = title });
                panel.Add(new C3Rule());
                var skin = new C3Skin { style = { flexGrow = 1 } };
                var columns = new C3Flex { Direction = C3FlexDirection.Row, Gap = C3Space.Block, Padding = new C3Insets(C3Space.Tight, C3Space.Inset) };
                skin.Add(columns);
                panel.Add(skin);
                // A long side stands in two columns.
                bool compact = side.Count > MostInColumn;
                int perColumn = compact ? (side.Count + 1) / 2 : side.Count;
                // Nations nobody knows yet are no news.
                string random = text.Translate("Random");
                bool nations = side.Any(player => player.Nation != random && player.Nation != "?");
                bool teams = shown.Select(player => player.Team).Where(team => team != 0).Distinct().Count() > 2;
                panel.style.width = compact ? 640 : 420;
                for (int start = 0; start < side.Count; start += Math.Max(1, perColumn))
                {
                    var column = new C3Flex { Gap = compact ? C3Space.Hairline : C3Space.Tight, Grow = 1, Shrink = 1 };
                    column.style.flexBasis = 0;
                    column.style.minWidth = 0;
                    foreach (C3LoadingPlayer player in side.Skip(start).Take(perColumn))
                    {
                        var row = Row();
                        var flag = new C3Image
                        {
                            Source = "hud-material://customgame.flag.2",
                            Tint = C3PlayerColors.FlagOf(process, player.Color),
                            pickingMode = PickingMode.Ignore
                        };
                        flag.AddToClassList("c3-loading-flag");
                        row.Add(flag);
                        Label Told(string told, Color color, bool grows)
                        {
                            // Names are shown as given.
                            Label label = Cell(new Label { enableRichText = false }, 0, "c3-loading-cell");
                            C3UiText.Literal(label, told);
                            label.style.color = color;
                            label.style.flexShrink = grows ? 1 : 0;
                            label.style.flexGrow = grows ? 1 : 0;
                            label.style.minWidth = 0;
                            row.Add(label);
                            return label;
                        }
                        Told(player.Name, C3MenuParts.Bright, true);
                        if (player.Bot is { Length: > 0 } bot) Told(bot, C3MenuParts.Quiet, false);
                        if (nations) Told(player.Nation, C3MenuParts.Quiet, false);
                        if (teams && player.Team != 0)
                            Told(player.Team.ToString(CultureInfo.CurrentCulture), C3MenuParts.Busy, false).tooltip = text.Key("customgame.text.team", "Team");
                        column.Add(row);
                    }
                    columns.Add(column);
                }
            }

            ShowSettings(rows);

            minimap.Clear();
            if (map != null) minimap.Add(map);
            minimapFrame.style.display = map != null ? DisplayStyle.Flex : DisplayStyle.None;
            match.style.display = DisplayStyle.Flex;
        }

        private void ShowSettings(IEnumerable<(string Setting, string Value)> rows)
        {
            // Two lines over the players: the land, then the match.
            static string Small(string value) => value.Length == 0 ? value : char.ToLower(value[0]) + value[1..];
            List<string> told = rows.Select(row => row.Setting + ": " + Small(row.Value)).ToList();
            string Line(IEnumerable<string> parts) => string.Join(", ", parts.Select((part, index) => index == 0 ? part : Small(part)));
            int land = Math.Min(4, told.Count);
            settings.text = Line(told.Take(land)) + (told.Count > land ? "\n" + Line(told.Skip(land)) : string.Empty);
        }

        // A generated match's countries; player: the name of who plays the
        // country of a slot, unless a bot does. known: whether the player
        // knows a country's nation, by its index; another shows as Random,
        // as the lobby did.
        public void ShowMatch(C3Process process, C3MatchSetup setup, Func<int, string> player, Func<int, bool> known,
            VisualElement? map, C3MatchPresets? presets = null, Func<int, bool>? ally = null)
        {
            var shown = new List<C3LoadingPlayer>();
            for (int index = 0; index < setup.Countries.Count; index++)
            {
                C3MatchCountry country = setup.Countries[index];
                shown.Add(new C3LoadingPlayer(country.Bot is { } bot ? text.BotPlayerName(country.NameKey, bot) : player(country.Slot),
                    known(index) ? text.Country(country.CountrySid) : text.Translate("Random"), country.Team,
                    country.Color, country.Bot is { } type ? text.BotLabel(type) : null, ally?.Invoke(index) == true));
            }
            ShowMatch(process, shown, presets != null
                ? C3MatchSettingsPanel.LoadingSettings(text, presets, setup) : Array.Empty<(string, string)>(), map);
            if (presets != null) return;
            var request = new CancellationTokenSource();
            presetCancellation = request;
            C3Background.Run("loading screen presets", async () =>
            {
                try
                {
                    C3MatchPresets ready = await C3WorldCatalogLoader.SummaryPresetsAsync(process.Install, setup.Rules,
                        cancellationToken: request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    ShowSettings(C3MatchSettingsPanel.LoadingSettings(text, ready, setup));
                }
                finally
                {
                    if (presetCancellation == request) presetCancellation = null;
                    request.Dispose();
                }
            }, request.Token);
        }

        // Whether the player of country local (null: watching every country;
        // negative: none known) sees country index's side: its own or an ally's.
        public static bool Allied(IReadOnlyList<int> teams, int? local, int index) =>
            local is not { } own || own >= 0 && (index == own || teams[index] != 0 && teams[index] == teams[own]);

        private static C3Flex Row()
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            row.AddToClassList("c3-loading-row");
            return row;
        }

        private static Label Cell(Label label, float width, params string[] classes)
        {
            label.pickingMode = PickingMode.Ignore;
            if (width > 0) label.style.width = width;
            foreach (string className in classes) label.AddToClassList(className);
            return label;
        }

        // On the thread that finished the phase.
        private void Reach(string phase)
        {
            if (!Milestones.TryGetValue(phase, out var reached)) return;
            lock (progressLock)
            {
                if (reached.Share > progress)
                {
                    progress = reached.Share;
                    reachedAt = Stopwatch.GetTimestamp();
                }
                if (reached.Step == null || reached.Share < stepShare) return;
                stepShare = reached.Share;
                step = reached.Step;
            }
        }

        private void ShowProgress()
        {
            float reached;
            long since;
            string? reachedStep;
            lock (progressLock)
            {
                reached = progress;
                since = reachedAt;
                reachedStep = step;
            }
            string text = reachedStep == null ? statusText : Step(this.text, reachedStep);
            if (status.text != text) status.text = text;
            // Between phases the bar heads for the next one at the measured
            // load's pace, slowing so it never arrives before the phase ends;
            // a phase that ends early is caught up over a few ticks.
            float next = 1;
            foreach ((float share, _) in Milestones.Values)
                if (share > reached && share < next) next = share;
            double elapsed = (Stopwatch.GetTimestamp() - since) / (double)Stopwatch.Frequency;
            double expected = Math.Max((next - reached) * ReferenceSeconds, .1);
            float target = reached + (next - reached) * (float)(1 - Math.Exp(-elapsed / expected));
            float shown = shownProgress < 0 ? target : Mathf.Max(shownProgress, Mathf.Lerp(shownProgress, target, .25f));
            if (Mathf.Abs(shown - shownProgress) < .0005f) return;
            shownProgress = shown;
            meter.style.width = Length.Percent(shown * 100);
            percent.text = Mathf.FloorToInt(shown * 100).ToString(CultureInfo.CurrentCulture) + "%";
        }

        internal static Texture2D Gradient(int width, int height, Func<float, float, float> alpha)
        {
            var texture = C3GeneratedObject.Mark(new Texture2D(width, height, TextureFormat.RGBA32, false)
            {
                name = "C3 Loading Shade", wrapMode = TextureWrapMode.Clamp
            });
            var pixels = new Color32[width * height];
            // Rows run bottom up: v is 0 at the bottom edge.
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                pixels[y * width + x] = new Color32(0, 0, 0,
                    (byte)Mathf.RoundToInt(Mathf.Clamp01(alpha((x + .5f) / width, (y + .5f) / height)) * 255));
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return texture;
        }

        private void Arrange()
        {
            artwork.style.width = contentRect.width;
            artwork.style.height = contentRect.height;
            C3UiScale.Of(this)?.FitDesign(layout, contentRect.size, DesignSize, new Rect(Vector2.zero, DesignSize));
        }

        public async Task FadeToAsync(float opacity, float duration, CancellationToken cancellationToken)
        {
            float from = style.opacity.value;
            double started = Time.realtimeSinceStartupAsDouble;
            float fade;
            do
            {
                await Awaitable.NextFrameAsync(cancellationToken);
                fade = Mathf.Clamp01((float)(Time.realtimeSinceStartupAsDouble - started) / duration);
                style.opacity = Mathf.Lerp(from, opacity, Mathf.SmoothStep(0, 1, fade));
            } while (fade < 1);
            // Present the opaque artwork before synchronous loading work starts.
            await Awaitable.NextFrameAsync(cancellationToken);
        }
    }
}
