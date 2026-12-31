// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Lobby;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    /// <summary>
    /// The small, session-independent launcher menu. Hosts decide what each
    /// request means and may replace this element with another screen.
    /// </summary>
    public sealed class C3MainMenuScreen : C3Screen
    {
        private readonly C3Sidebar sidebar;
        private readonly VisualElement workspace;
        private readonly VisualElement stack;
        // The screen beside the sidebar (Custom Game, Load Game), its window
        // and its button.
        private (VisualElement Screen, C3Modal Window, C3Button Button)? section;

        private readonly C3Button campaign;
        private readonly C3Button customGame;
        private readonly C3Button multiplayer;
        private readonly C3Button loadGame;
        private readonly C3Button editor;
        private readonly C3Button settings;
        private readonly C3Button addons;
        private readonly C3Button achievements;
        private readonly C3Button exit;
        private readonly C3Paper rejoinPaper;
        private readonly C3Button rejoin;
        private readonly C3Button abandon;
        private readonly C3Button stopServer;
        private readonly C3Button handover;
        private readonly Label rejoinStatus;
        private C3ConfirmDialog? confirmation;
        // The open confirmation is Stop server's.
        private C3ConfirmDialog? stopConfirmation;
        private bool rejoinable;
        // Rejoin only tries again: the coordinator refused the player.
        private bool retriable;
        // The paper shows: Abandon always dismisses it.
        private bool abandonable;
        // The player's own server plays on without it: Stop server ends it.
        private bool stoppable;
        // The match goes on without its host's computer, here or in another player's room.
        private bool handsOver;
        private readonly List<C3Button> buttons = new();
        private readonly C3ScreenNotice notice;
        private bool busy;

        public C3MainMenuScreen()
        {
            name = "main-menu";
            PrimaryControl = "multiplayer";
            AddToClassList("c3-main-menu");
            styleSheets.Add(Resources.Load<StyleSheet>("C3Menu")
                ?? throw new InvalidOperationException("C3Menu.uss is missing."));
            focusable = true;

            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3MainMenu")
                ?? throw new InvalidOperationException("C3MainMenu.uxml is missing.");
            template.CloneTree(this);
            C3Image artwork = this.Q<C3Image>("background");
            artwork.Source = C3Backgrounds.Menu;
            artwork.BackgroundSize = C3BackgroundSize.Cover;
            sidebar = this.Q<C3Sidebar>("sidebar");
            sidebar.Centered = true;
            workspace = this.Q("workspace");
            sidebar.Workspace = workspace;
            sidebar.Fitted += (_, windowSize) =>
            {
                if (section is { } open) open.Window.DesignSize = windowSize;
            };
            stack = this.Q<VisualElement>("stack");
            this.Q<Label>("status").RemoveFromHierarchy();
            notice = new C3ScreenNotice(this);

            buttons.AddRange(stack.Query<C3Button>().ToList());
            // A section's button does nothing while its screen stands beside the sidebar.
            campaign = Bind("campaign", () =>
            {
                if (section?.Button != campaign) CampaignRequested?.Invoke();
            });
            campaign.SetCaptionKey("ui.load_game.campaigns", "Campaign");
            campaign.style.display = DisplayStyle.None;
            customGame = Bind("custom-game", () =>
            {
                if (section?.Button != customGame) CustomGameRequested?.Invoke();
            });
            // Bots play in a room: the menu offers no game of their own.
            customGame.style.display = DisplayStyle.None;
            multiplayer = Bind("multiplayer", () => MultiplayerRequested?.Invoke());
            multiplayer.SetCaptionKey("menu.btn.multiplayer", "Multiplayer");
            loadGame = Bind("load-game", () =>
            {
                if (section?.Button != loadGame) LoadGameRequested?.Invoke();
            });
            loadGame.SetCaptionKey("ui.menu.saves", "Saves and Replays");
            settings = Bind("settings", () => SettingsRequested?.Invoke());
            addons = Bind("addons", () => AddonsRequested?.Invoke());
            achievements = Bind("achievements", () => AchievementsRequested?.Invoke());
            editor = Bind("editor", () => EditorRequested?.Invoke());
            // Beside a section, Exit is Main Menu.
            exit = Bind("exit", () => (section == null ? ExitRequested : BackRequested)?.Invoke());
            rejoinPaper = this.Q<C3Paper>("rejoin");
            C3Layers.Follow(rejoinPaper, sidebar.Column);
            rejoin = Bind("rejoin-button", () => RejoinRequested?.Invoke());
            abandon = Bind("abandon", ConfirmAbandon);
            stopServer = Bind("stop-server", ConfirmStopServer);
            handover = Bind("handover", () => HandoverRequested?.Invoke());
            rejoinStatus = this.Q<Label>("rejoin-status");
            C3UiText.ApplyKey(this.Q<Label>("rejoin-title"), "ui.rejoin.title", "Match in progress");
            C3UiText.ApplyKey(this.Q<Label>("rejoin-description"), "ui.rejoin.description",
                "You left an unfinished match. Abandoning counts as a defeat.");
            buttons.Add(rejoin);
            buttons.Add(abandon);
            buttons.Add(stopServer);
            buttons.Add(handover);
            resume = new C3Button { name = "resume", Size = C3ButtonSize.Large };
            resume.SetCaptionKey("ui.menu.resume", "Continue");
            resume.clicked += () =>
            {
                if (lastMatch != null) ResumeRequested?.Invoke(lastMatch);
            };
            buttons.Add(resume);
            Arrange();
            foreach (C3Button button in buttons) button.SetEnabled(IsInteractive(button));
        }

        // The last match alone that can go on; none hides the button.
        private readonly C3Button resume;
        private string? lastMatch;
        private readonly Label playerLine = C3MenuParts.Note("player-line", 17);
        private readonly Label onlineLine = C3MenuParts.Note("online-line");
        private readonly Label resumeMap = C3MenuParts.Note("resume-map");
        private readonly Label resumeTime = C3MenuParts.Note("resume-time");

        // What most players come for stands first, every button alike, Exit at
        // the bottom.
        private void Arrange()
        {
            C3Flex groups = this.Q<C3Flex>("groups"), actions = this.Q<C3Flex>("actions"), footer = this.Q<C3Flex>("footer");
            actions.Gap = C3Space.Gap;
            actions.Add(C3MenuParts.Entry(C3MenuParts.Wide(multiplayer), onlineLine));
            foreach (C3Button button in new[] { customGame, loadGame, settings, addons, editor, achievements })
                actions.Add(C3MenuParts.Wide(button));
            actions.Insert(actions.IndexOf(customGame) + 1, C3MenuParts.Entry(C3MenuParts.Wide(resume), resumeMap, resumeTime));
            groups.Insert(0, playerLine);
            var own = new C3Flex { name = "section-actions", Gap = C3Space.Gap, Align = C3FlexAlign.Center };
            own.style.display = DisplayStyle.None;
            groups.Insert(0, own);
            this.Q("maps").RemoveFromHierarchy();
            this.Q("setup").RemoveFromHierarchy();
            C3MenuParts.Wide(exit);
            C3MenuParts.Column(this.Q<C3Flex>("menu"), groups, footer);
            stack.style.width = 294;
            sidebar.Attended += name =>
            {
                beside = name == null ? null : stack.Q<C3Button>(name);
                foreach (C3Button button in new[] { settings, addons, achievements }) button.Checked = button == beside;
                sidebar.WindowExit = section == null ? exit : null;
                ShowColumn();
            };
            ShowPlayer(null);
            ShowOnline(null);
            ShowResume(null);

            // The unfinished match stands in the middle of the picture, its way back first.
            C3Flex content = this.Q<C3Flex>("rejoin-content"), body = this.Q<C3Flex>("rejoin-body");
            content.Padding = new C3Insets(C3Space.Block);
            this.Q<C3Flex>("rejoin-actions").RemoveFromHierarchy();
            var back = new C3Flex { name = "rejoin-back", Gap = C3Space.Inset, Align = C3FlexAlign.Center, Padding = new C3Insets(C3Space.Gap, C3Space.None) };
            foreach (C3Button button in new[] { rejoin, handover })
            {
                button.Size = C3ButtonSize.Large;
                button.style.width = button.style.minWidth = button.style.maxWidth = 300;
                button.style.height = button.style.minHeight = 51;
                back.Add(button);
            }
            var leave = new C3Flex { name = "rejoin-leave", Direction = C3FlexDirection.Row, Justify = C3FlexJustify.SpaceBetween };
            leave.Add(C3MenuParts.Link(abandon, paper: true));
            leave.Add(C3MenuParts.Link(stopServer, paper: true));
            body.Add(back);
            body.Add(leave);
            rejoinPaper.style.left = Length.Percent(50);
            rejoinPaper.style.top = Length.Percent(50);
            rejoinPaper.style.translate = new Translate(Length.Percent(-50), Length.Percent(-50));
            rejoinPaper.style.transformOrigin = new TransformOrigin(Length.Percent(50), Length.Percent(50));
            sidebar.Fitted += (scale, _) => rejoinPaper.style.marginLeft = -C3Sidebar.DesignWidth * scale / 2;
        }

        // The button whose window (the settings, say) stands beside the column.
        private C3Button? beside;

        // Alone the column holds everything; beside a section or a window the
        // menu's main places; beside the bots game that game's own start.
        private void ShowColumn()
        {
            bool alone = section == null && beside == null, starts = section?.Button == customGame;
            DisplayStyle Shown(bool shown) => shown ? DisplayStyle.Flex : DisplayStyle.None;
            // The screen beside it has an "actions" of its own.
            stack.Q("section-actions").style.display = Shown(starts);
            this.Q("multiplayer-entry").style.display = loadGame.style.display = Shown(!starts);
            addons.style.display = Shown(alone || starts || beside == addons);
            editor.style.display = Shown(alone);
            achievements.style.display = Shown(alone || beside == achievements);
            playerLine.style.display = Shown(alone && playerLine.text.Length > 0);
            this.Q("resume-entry").style.display = Shown(alone && lastMatch != null);
            exit.Caption = section == null && beside == null ? "Exit" : "@ui.multiplayer.back";
            sidebar.Centered = alone;
        }

        // Whom the others see: the name the player goes by; empty hides the line.
        public void ShowPlayer(string? player) => C3MenuParts.Say(playerLine, string.IsNullOrEmpty(player) ? null
            : C3UiText.KeyOf(this, "ui.menu.playing_as", "Playing as %name%").Replace("%name%", player));

        // How many players the coordinator has with it now; null while unknown.
        public void ShowOnline(int? players) => C3MenuParts.Say(onlineLine, players is { } count
            ? C3UiText.KeyOf(this, "ui.menu.online_now", "online now: %count%").Replace("%count%", count.ToString())
            : null, players > 0 ? C3MenuParts.Good : C3MenuParts.Quiet);

        // The match Continue opens: its file, what it is and when it was played.
        public void ShowResume(string? path, string? what = null, string? when = null)
        {
            lastMatch = path;
            this.Q("resume-entry").style.display = path == null || section != null || beside != null ? DisplayStyle.None : DisplayStyle.Flex;
            resume.SetEnabled(!busy && path != null);
            C3MenuParts.Say(resumeMap, what);
            C3MenuParts.Say(resumeTime, when);
        }

        public event Action<string>? ResumeRequested;

        public event Action? CampaignRequested;
        public event Action? CustomGameRequested;
        public event Action? MultiplayerRequested;
        public event Action? LoadGameRequested;
        public event Action? EditorRequested;
        public event Action? SettingsRequested;
        public event Action? AddonsRequested;
        public event Action? AchievementsRequested;
        public event Action? ExitRequested;
        // Main Menu beside a section: back to the menu alone.
        public event Action? BackRequested;
        public event Action? RejoinRequested;

        // Raised once the player confirmed giving the seat up; the paper is
        // hidden already.
        public event Action? AbandonRequested;

        // Raised once the host confirmed stopping its server for everyone.
        public event Action? StopServerRequested;

        // The match goes on from a copy: here, or in the room it goes on in already.
        public event Action? HandoverRequested;

        // The remembered match's line on the rejoin paper; null hides the
        // paper. Rejoin waits for the match server to answer (available);
        // with retry, it tries reaching it again; with stopped, the server
        // does not answer and Rejoin is hidden. Abandon is offered whatever
        // the server's state.
        public void ShowRejoin(string? status, bool available, bool retry = false, bool stopped = false)
        {
            rejoinPaper.style.display = status == null ? DisplayStyle.None : DisplayStyle.Flex;
            rejoinStatus.text = status ?? string.Empty;
            rejoinable = status != null && available;
            retriable = status != null && retry;
            abandonable = status != null;
            rejoin.style.display = status != null && stopped ? DisplayStyle.None : DisplayStyle.Flex;
            rejoin.SetEnabled(!busy && (rejoinable || retriable));
            abandon.SetEnabled(!busy && abandonable);
            if (status == null)
            {
                CloseConfirmation();
                ShowStopServer(false);
                ShowHandover(null);
            }
        }

        // The rejoin paper's way on with a match whose host's computer is
        // gone, in Rejoin's place; null hides it, as ShowRejoin(null) does.
        public void ShowHandover(string? caption)
        {
            handsOver = caption != null;
            handover.style.display = handsOver ? DisplayStyle.Flex : DisplayStyle.None;
            if (caption != null) handover.Caption = caption;
            handover.SetEnabled(!busy && handsOver);
        }

        // The rejoin paper's Stop server, for the player's own server that
        // plays on without it; ShowRejoin(null) hides it too.
        public void ShowStopServer(bool shown)
        {
            stoppable = shown;
            stopServer.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
            stopServer.SetEnabled(!busy && shown);
            // A confirmation for a stop no longer offered would do nothing.
            if (!shown && confirmation != null && confirmation == stopConfirmation) CloseConfirmation();
        }

        // details: the failed server's output, shown collapsed under the message.
        public void ShowLaunchFailure(string message, string? details = null)
        {
            SetBusy(false);
            notice.Show(string.IsNullOrWhiteSpace(message) ? C3UiText.KeyOf(this, "ui.menu.unable_to_start", "Unable to start.") : message,
                details);
        }

        public void SetBusy(bool value)
        {
            busy = value;
            foreach (C3Button button in buttons) button.SetEnabled(!busy && IsInteractive(button));
            notice.Show(busy ? C3UiText.KeyOf(this, "ui.menu.starting", "Starting...") : string.Empty, progress: busy);
        }

        // Campaign, Custom Game or Load Game beside the sidebar, its button marked and
        // its window as wide as it was authored, no wider than the room there.
        public void ShowSection(string button, VisualElement screen, C3Modal window)
        {
            if (section is { } open) CloseSection(open.Screen);
            // Read before the sidebar moves aside: its refit gives the window the room's size.
            float authoredWidth = window.DesignSize.x;
            section = (screen, window, stack.Q<C3Button>(button));
            section.Value.Button.Checked = true;
            workspace.Add(screen);
            this.Q("section-actions").Clear();
            if (screen is C3UI.Screens.CustomGame.C3CustomGameScreen bots) bots.MoveActions(this.Q("section-actions"));
            ShowColumn();
            sidebar.WindowWidth = authoredWidth;
        }

        // The menu stands alone again when screen is the one beside it.
        public void CloseSection(VisualElement screen)
        {
            if (section is not { } open || open.Screen != screen) return;
            section = null;
            open.Button.Checked = false;
            screen.RemoveFromHierarchy();
            this.Q("section-actions").Clear();
            ShowColumn();
            sidebar.WindowWidth = null;
        }

        public void FocusDefaultAction() => (multiplayer.canGrabFocus ? multiplayer : editor).Focus();

        // Buttons without a handler stay visible but disabled until their feature lands.
        private C3Button Bind(string name, Action handler)
        {
            C3Button button = this.Q<C3Button>(name)
                ?? throw new InvalidOperationException($"C3MainMenu.uxml has no '{name}' button.");
            button.clicked += handler;
            return button;
        }

        private bool IsInteractive(C3Button button) =>
            button == campaign ||
            button == customGame ||
            button == multiplayer ||
            button == loadGame ||
            button == resume && lastMatch != null ||
            button == editor ||
            button == settings || button == addons || button == achievements || button == exit ||
            button == rejoin && (rejoinable || retriable) || button == abandon && abandonable ||
            button == stopServer && stoppable || button == handover && handsOver;

        private void ConfirmAbandon()
        {
            if (confirmation != null) return;
            confirmation = new C3ConfirmDialog("@ui.rejoin.abandon.title", "@ui.rejoin.abandon.message",
                "@ui.rejoin.abandon", "@btn.approve.no");
            confirmation.Confirmed += () =>
            {
                ShowRejoin(null, false);
                AbandonRequested?.Invoke();
            };
            confirmation.Cancelled += CloseConfirmation;
            confirmation.Open(this);
            confirmation.schedule.Execute(() => confirmation?.CancelButton.Focus()).ExecuteLater(1);
        }

        private void ConfirmStopServer()
        {
            if (confirmation != null) return;
            confirmation = new C3ConfirmDialog("@ui.rejoin.stop_server.title", "@ui.rejoin.stop_server.message",
                "@ui.rejoin.stop_server", "@btn.cancel");
            stopConfirmation = confirmation;
            confirmation.Confirmed += () =>
            {
                CloseConfirmation();
                StopServerRequested?.Invoke();
            };
            confirmation.Cancelled += CloseConfirmation;
            confirmation.Open(this);
            confirmation.schedule.Execute(() => confirmation?.CancelButton.Focus()).ExecuteLater(1);
        }

        private void CloseConfirmation()
        {
            confirmation?.RemoveFromHierarchy();
            confirmation = null;
        }
    }
}
