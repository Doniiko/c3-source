// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Menu;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Lobby
{
    public enum C3MultiplayerMode { Lan, Online }

    // The multiplayer screen: a nav panel, the LAN or online room list with
    // filters, Create Game, Join Game and Join by IP in one window, and online
    // the global chat drawer with who is online. A room the player is in
    // takes the window's place; the player may browse rooms and come back to
    // it without leaving it. A view only: the menu feeds it rooms, players
    // and chat, and acts on its requests.
    public sealed partial class C3MultiplayerScreen : C3Screen
    {
        private readonly C3Modal window;
        private readonly C3Sidebar sidebar;
        private readonly VisualElement workspace;
        private readonly VisualElement communitySlot;
        private readonly C3Process process;
        // The base game's: what the filters offer and the room list labels by.
        private C3MatchPresets presets = C3MatchPresets.None;
        private CancellationTokenSource? presetCancellation;
        private readonly C3UiText text;
        private readonly C3Table table;
        // Beside the rooms and under them, online: who is there and the chat.
        private readonly C3Metal usersPanel = new() { name = "users-panel" };
        private readonly C3Metal chatPanel = new() { name = "chat-panel" };
        private readonly VisualElement usersHost = new();
        private readonly Label usersTitle = new() { name = "users-title" };
        private readonly C3Button filterLink = new() { name = "show-filters" };
        private readonly Label accountNote = C3MenuParts.Note("account-note");
        private bool filtersShown;
        private readonly C3Select mapType;
        private readonly C3Select size;
        private readonly C3Select resources;
        private readonly C3Select peace;
        private readonly C3Select playerCount;
        private readonly C3Checkbox hideFull;
        private readonly C3Checkbox hidePassword;
        private readonly C3Input search;
        private readonly C3ScreenNotice notice;
        private readonly C3OnlineCommunity community;
        private readonly bool showVersionColumn;
        private C3MultiplayerMode mode;
        private IReadOnlyList<C3MultiplayerRoom> rooms = Array.Empty<C3MultiplayerRoom>();
        private List<C3MultiplayerRoom> listed = new();
        // The rooms came at least once since the mode changed: an empty list is an answer.
        private bool roomsKnown;
        private C3LobbyRoomScreen? room;
        private bool roomShown;
        // What the player asked for before leaving the room for it.
        private Action? afterLeaving;
        private C3ConfirmDialog? leaving;
        // The online room's coordinator name, null for a LAN room.
        private string? roomKey;
        private C3LobbyDialog? dialog;
        private C3ConfirmDialog? signingOut;
        private bool signedIn;
        private string? accountNickname;
        private readonly C3Button signInPage = new("@ui.multiplayer.sign_in_telegram");
        private readonly C3Button tablePage = new("@ui.multiplayer.players_table");
        private readonly C3Button matchesPage = new("@ui.multiplayer.match_records");
        private (bool Table, bool Matches, bool SignIn) pages;

        // The chat drawer's design width.
        private const float ChatWidth = 1190;

        public C3MultiplayerScreen(C3Process process, C3UiText text, C3MultiplayerMode mode,
            C3BuildKind buildKind = C3Build.Kind)
        {
            this.process = process;
            this.text = text;
            showVersionColumn = buildKind != C3BuildKind.Production;
            name = "multiplayer";
            focusable = true;
            AddToClassList("c3-multiplayer-screen");
            (Resources.Load<VisualTreeAsset>("C3MultiplayerScreen")
                ?? throw new InvalidOperationException("C3MultiplayerScreen.uxml is missing.")).CloneTree(this);
            window = this.Q<C3Modal>("window");
            window.DismissRequested += Escape;
            sidebar = this.Q<C3Sidebar>("sidebar");
            C3Layers.Follow(this.Q("connection-paper"), sidebar.Column);
            C3Layers.Follow(this.Q("sign-in-paper"), sidebar.Column);
            workspace = this.Q("workspace");
            sidebar.Workspace = workspace;
            sidebar.Fitted += Arrange;
            communitySlot = this.Q("community-slot");
            table = this.Q<C3Table>("rooms");
            table.Scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            search = this.Q<C3Input>("search");
            notice = new C3ScreenNotice(this);
            mapType = Filter("map-type", "@ui.multiplayer.all_maps", MapChoices(C3MatchChoices.TerrainType));
            size = Filter("map-size", "@ui.multiplayer.any_size", MapChoices(C3MatchChoices.MapSize));
            resources = Filter("resources", "@ui.multiplayer.any_resources", presets.Resources.Rows.Select(row => row.Label));
            peace = Filter("peace", "@ui.multiplayer.any_peace", presets.PeaceTimes.Rows.Select(row => row.Label));
            playerCount = Filter("player-count", "@ui.multiplayer.any_players",
                Enumerable.Range(1, C3LobbyState.MaximumPlayers).Select(count => count.ToString()));
            hideFull = this.Q<C3Checkbox>("hide-full");
            hidePassword = this.Q<C3Checkbox>("hide-password");
            hideFull.RegisterValueChangedCallback(_ => Refresh());
            hidePassword.RegisterValueChangedCallback(_ => Refresh());
            search.RegisterValueChangedCallback(_ => Refresh());
            // Every room shows until the player hides some: a full one says so itself.
            hideFull.SetValueWithoutNotify(false);
            table.Activated += _ =>
            {
                if (Selected is { Watchable: true, Joinable: false }) OutOfRoom(WatchSelected);
                else JoinOrReturn();
            };
            this.Q<C3Button>("refresh").clicked += () => RefreshRequested?.Invoke();
            this.Q<C3Button>("connection-retry").clicked += () => RefreshRequested?.Invoke();
            this.Q<C3Button>("create").clicked += () => OutOfRoom(OpenCreate);
            this.Q<C3Button>("join-ip").clicked += () => OutOfRoom(() =>
            {
                // An address is joined over the local network's list, whichever shows.
                if (this.mode != C3MultiplayerMode.Lan) SwitchMode(C3MultiplayerMode.Lan);
                OpenJoinByAddress();
            });
            this.Q<C3Button>("settings").clicked += () => SettingsRequested?.Invoke();
            this.Q<C3Button>("addons").clicked += () => AddonsRequested?.Invoke();
            this.Q<C3Button>("sign-out").clicked += ConfirmSignOut;
            this.Q<C3Button>("account").clicked += () => AccountRequested?.Invoke();
            C3TextMarkup.Links(this.Q<Label>("sign-in-message"), C3TextColors.InkLink, C3TextColors.InkLinkHover);
            this.Q<C3Button>("sign-in-start").clicked += () => SignInRequested?.Invoke();
            this.Q<C3Button>("sign-in-open").clicked += () => SignInReopenRequested?.Invoke();
            this.Q<C3Button>("sign-in-cancel").clicked += () =>
            {
                ShowSignIn();
                SignInCancelled?.Invoke();
            };
            VisualElement navigation = this.Q("nav-buttons");
            int place = navigation.IndexOf(this.Q("account"));
            foreach ((string key, C3Button button, C3OnlinePage page) in new[]
                     {
                         ("telegram", signInPage, C3OnlinePage.SignIn), ("table", tablePage, C3OnlinePage.Table), ("matches", matchesPage, C3OnlinePage.Matches)
                     })
            {
                button.name = "online-" + key;
                button.Size = C3ButtonSize.Medium;
                button.style.paddingLeft = button.style.paddingRight = 12;
                button.style.display = DisplayStyle.None;
                button.clicked += () => PageRequested?.Invoke(page);
                navigation.Insert(place++, button);
            }
            this.Q<C3Button>("current-mode").clicked += () => Browse(this.mode);
            this.Q<C3Button>("switch-mode").clicked += () => Browse(this.mode == C3MultiplayerMode.Online ? C3MultiplayerMode.Lan : C3MultiplayerMode.Online);
            this.Q<C3Button>("return-room").clicked += () => PresentRoom(true);
            this.Q<C3Button>("leave-room").clicked += () => room?.Leave();
            this.Q<C3Button>("back").clicked += GoBack;
            C3Layers.Register(this, () =>
            {
                Escape();
                return true;
            });
            community = new C3OnlineCommunity(text, process.Settings);
            community.Submitted += text => ChatSubmitted?.Invoke(text);
            communitySlot.Add(community);
            community.OwnNickname = process.Settings.Current.EffectivePlayerName;
            BuildWindow();
            BuildSidebar();
            community.Counted += count => usersTitle.text = text.Key("ui.multiplayer.users", "Online: %count%").Replace("%count%", count.ToString());
            Localize();
            SwitchMode(mode);
            C3Image artwork = this.Q<C3Image>("artwork");
            artwork.Source = C3Backgrounds.Multiplayer;
            artwork.BackgroundSize = C3BackgroundSize.Cover;
            artwork.BackgroundPosition = new Vector2(.5f, .5f);
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                process.UiScale.Changed += PreferencesChanged;
                if (presetCancellation == null && presets == C3MatchPresets.None) LoadPresets();
                Fit();
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                process.UiScale.Changed -= PreferencesChanged;
                presetCancellation?.Cancel();
                presetCancellation = null;
                CloseOverlay();
            });
            LoadPresets();
        }

        private void LoadPresets()
        {
            var request = new CancellationTokenSource();
            presetCancellation = request;
            C3Background.Run("room list presets", async () =>
            {
                try
                {
                    C3MatchPresets ready = await C3WorldCatalogLoader.SummaryPresetsAsync(process.Install, C3MatchRules.Default,
                        cancellationToken: request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    presets = ready;
                    SetChoices(mapType, MapChoices(C3MatchChoices.TerrainType));
                    SetChoices(size, MapChoices(C3MatchChoices.MapSize));
                    SetChoices(resources, presets.Resources.Rows.Select(row => row.Label));
                    SetChoices(peace, presets.PeaceTimes.Rows.Select(row => row.Label));
                    Refresh();
                }
                finally
                {
                    if (presetCancellation == request) presetCancellation = null;
                    request.Dispose();
                }
            }, request.Token);
        }

        private static void SetChoices(C3Select select, IEnumerable<string> choices)
        {
            string previous = select.value;
            string first = select.choices[0];
            select.choices = new[] { first }.Concat(choices).ToList();
            select.SetValueWithoutNotify(select.choices.Contains(previous) ? previous : first);
        }

        // The rooms, with who is online beside them and the chat under both.
        private void BuildWindow()
        {
            C3Flex main = this.Q<C3Flex>("main"), filters = this.Q<C3Flex>("filters");
            VisualElement rooms = table.parent, heading = this.Q("heading");
            Label shown = this.Q<Label>("rooms-shown");
            VisualElement empty = this.Q("rooms-empty");
            heading.RemoveFromHierarchy();
            main.Gap = C3Space.Block;

            var head = new C3SkinHeader { name = "rooms-header" };
            var line = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Panel, Grow = 1,
                Padding = new C3Insets(C3Space.None, C3Space.Panel, C3Space.None, C3Space.Gap) };
            shown.style.flexGrow = 1;
            shown.style.fontSize = 17;
            C3Button refresh = C3MenuParts.Link(this.Q<C3Button>("refresh"));
            C3MenuParts.Link(filterLink);
            filterLink.clicked += () =>
            {
                filtersShown = !filtersShown;
                ShowFilters();
            };
            line.Add(shown);
            line.Add(refresh);
            line.Add(filterLink);
            head.Add(line);

            // Three filters to a row, the search among them.
            C3Flex Row(params VisualElement[] parts)
            {
                var row = new C3Flex { Direction = C3FlexDirection.Row, Gap = C3Space.Gap, Align = C3FlexAlign.Center };
                foreach (VisualElement part in parts)
                {
                    part.style.flexGrow = 1;
                    part.style.flexBasis = 0;
                    part.style.minWidth = 0;
                    row.Add(part);
                }
                return row;
            }
            filters.RemoveFromHierarchy();
            C3Flex first = Row(mapType, size, resources), second = Row(peace, playerCount, search),
                third = Row(hideFull, hidePassword, new VisualElement());
            filters.Direction = C3FlexDirection.Column;
            filters.Gap = C3Space.Inset;
            filters.Padding = new C3Insets(C3Space.Gap);
            filters.Add(first);
            filters.Add(second);
            filters.Add(third);
            var filterSkin = new C3Skin { name = "filter-panel" };
            filterSkin.style.flexShrink = 0;
            filterSkin.Add(filters);

            table.ShowHeader = false;
            table.RowHeight = RoomRowHeight;
            rooms.Clear();
            var listed = new VisualElement();
            listed.style.flexGrow = 1;
            listed.style.minHeight = 0;
            listed.Add(table);
            listed.Add(empty);
            rooms.Add(head);
            rooms.Add(new C3Rule());
            rooms.Add(filterSkin);
            rooms.Add(listed);
            rooms.style.flexBasis = 0;
            rooms.style.flexShrink = 1;

            var userHead = new C3SkinHeader { name = "users-header" };
            usersTitle.style.fontSize = 17;
            usersTitle.style.marginLeft = (float)C3Space.Gap;
            usersTitle.style.unityTextAlign = TextAnchor.MiddleLeft;
            userHead.Add(usersTitle);
            var userSkin = new C3Skin();
            userSkin.style.flexGrow = 1;
            userSkin.style.minHeight = 0;
            usersHost.style.flexGrow = 1;
            usersHost.style.minHeight = 0;
            userSkin.Add(usersHost);
            usersPanel.Add(userHead);
            usersPanel.Add(new C3Rule());
            usersPanel.Add(userSkin);
            usersPanel.style.width = 380;
            usersPanel.style.flexShrink = 0;
            chatPanel.style.height = 250;
            chatPanel.style.flexShrink = 0;

            var upper = new C3Flex { name = "upper", Direction = C3FlexDirection.Row, Gap = C3Space.Block, Grow = 1, Shrink = 1 };
            upper.style.minHeight = 0;
            upper.style.flexBasis = 0;
            upper.Add(rooms);
            upper.Add(usersPanel);
            main.Add(upper);
            main.Add(chatPanel);
            ShowFilters();
        }

        private const float RoomRowHeight = 76;

        private bool Filtered => mapType.index > 0 || size.index > 0 || resources.index > 0 || peace.index > 0 ||
            playerCount.index > 0 || hideFull.value || hidePassword.value || search.value.Trim().Length > 0;

        private void ShowFilters()
        {
            this.Q("filter-panel").style.display = filtersShown ? DisplayStyle.Flex : DisplayStyle.None;
            filterLink.Caption = filtersShown ? "@ui.multiplayer.filters_hide"
                : Filtered ? "@ui.multiplayer.filters_on" : "@ui.multiplayer.filters";
        }

        // What the player came for on top, the way back at the bottom.
        private void BuildSidebar()
        {
            C3Flex groups = this.Q<C3Flex>("nav-groups"), nav = this.Q<C3Flex>("nav-buttons"), browse = this.Q<C3Flex>("browse-actions"),
                card = this.Q<C3Flex>("room-card"), footer = this.Q<C3Flex>("footer-buttons");
            C3Button rooms = this.Q<C3Button>("current-mode"), change = this.Q<C3Button>("switch-mode"), address = this.Q<C3Button>("join-ip"),
                settings = this.Q<C3Button>("settings"), addons = this.Q<C3Button>("addons"), back = this.Q<C3Button>("back"),
                account = this.Q<C3Button>("account"), signOut = this.Q<C3Button>("sign-out"), create = this.Q<C3Button>("create"),
                leave = this.Q<C3Button>("leave-room");
            browse.Clear();
            browse.Add(C3MenuParts.Wide(create));
            groups.Insert(0, browse);
            groups.Insert(0, card);
            // From a room, the list of the others: a visit, not a way out.
            card.Gap = C3Space.Gap;
            this.Q<C3Flex>("room-actions").Gap = C3Space.Gap;
            C3MenuParts.Wide(this.Q<C3Button>("return-room"));
            rooms.Checked = false;
            card.Add(C3MenuParts.Wide(rooms));
            nav.Clear();
            nav.Gap = C3Space.Gap;
            foreach (C3Button button in new[] { change, address, settings, addons })
            {
                nav.Add(C3MenuParts.Wide(button));
            }
            C3MenuParts.Wide(leave);
            var who = new C3Flex { name = "account-lines", Gap = C3Space.Gap, Align = C3FlexAlign.Center };
            who.Add(accountNote);
            who.Add(C3MenuParts.Wide(signInPage));
            foreach (C3Button page in new[] { tablePage, matchesPage })
            {
                page.Size = C3ButtonSize.Small;
                page.style.width = page.style.minWidth = page.style.maxWidth = 176;
                page.style.paddingLeft = page.style.paddingRight = 10;
                page.Q<Label>("caption").style.whiteSpace = WhiteSpace.NoWrap;
                community.Links.Add(page);
            }
            who.Add(C3MenuParts.Wide(account));
            who.Add(C3MenuParts.Wide(signOut));
            groups.Add(who);
            footer.Clear();
            footer.Add(leave);
            footer.Add(C3MenuParts.Wide(back));
            groups.Add(footer);
            footer.Gap = C3Space.Gap;
            C3MenuParts.Column(this.Q<C3Flex>("nav"), groups, footer);
            this.Q<C3Sidebar>("sidebar").Attended += name =>
            {
                settings.Checked = name == settings.name;
                addons.Checked = name == addons.name;
            };
        }

        // The chat and the players in the window while it shows online, else
        // the strip under a room (strip: that there is one now).
        private void PlaceCommunity(bool strip)
        {
            bool online = mode == C3MultiplayerMode.Online, listing = online && window.style.display.value != DisplayStyle.None;
            if (listing) community.Dock(chatPanel, usersHost);
            else community.Undock();
            usersPanel.style.display = chatPanel.style.display = listing ? DisplayStyle.Flex : DisplayStyle.None;
            communitySlot.style.display = online && strip && !listing ? DisplayStyle.Flex : DisplayStyle.None;
        }

        public event Action? BackRequested;

        // Leaving the screen leaves the room too.
        private void GoBack() => OutOfRoom(() =>
        {
            CloseOverlay();
            BackRequested?.Invoke();
        }, leaves: true);

        // Escape never leaves a room: from the room list it goes back to it.
        private void Escape()
        {
            if (room != null) PresentRoom(true);
            else GoBack();
        }

        private void Browse(C3MultiplayerMode target)
        {
            if (mode != target) SwitchMode(target);
            else
            {
                bool pending = this.Q("connecting").style.display.value == DisplayStyle.Flex ||
                    this.Q("sign-in").style.display.value == DisplayStyle.Flex;
                ShowPage();
                if (pending) RefreshRequested?.Invoke();
            }
        }

        // Joining the room the player is in goes back to it.
        private void JoinOrReturn()
        {
            if (room != null && Selected is { } listed && (roomKey != null
                    ? listed.Key == roomKey
                    : listed.Name == room.GameName && listed.Host == room.HostName))
                PresentRoom(true);
            else OutOfRoom(JoinSelected);
        }

        // A c3:// link's room, as Join or Watch on its row would open it; a
        // room the list does not hold (null), or one the link cannot open
        // now, says why.
        public void OpenLinked(C3MultiplayerRoom? listed, bool watch)
        {
            if (listed == null)
            {
                ShowStatus(text.Key("ui.multiplayer.link_no_room",
                    "The link's room is not listed: it has closed, or the link is wrong."));
                return;
            }

            if (room != null && roomKey == listed.Key)
            {
                PresentRoom(true);
                return;
            }
            int row = listed.Key.Length == 0 ? -1 : this.listed.FindIndex(shown => shown.Key == listed.Key);
            if (row >= 0) table.Select(row);
            if (listed.BuildRefused || listed.OtherBuild != null && listed.Incompatible)
            {
                ShowStatus(OtherBuildText(listed));
                return;
            }
            if (watch ? !listed.Watchable : !listed.Joinable)
            {
                ShowStatus(watch
                    ? text.Key("ui.multiplayer.link_cannot_watch", "This room's match cannot be watched now.")
                    : text.Key("ui.multiplayer.link_cannot_join", "This room cannot be joined now."));
                return;
            }
            OutOfRoom(() =>
            {
                if (watch) Watch(listed);
                else Join(listed);
            });
        }

        // Another room, or none: the player leaves the current room first, and
        // the action goes on once it is gone (CloseRoom). leaves: the action
        // itself leaves it.
        private void OutOfRoom(Action action, bool leaves = false)
        {
            if (room == null)
            {
                action();
                return;
            }

            if (leaving != null) return;
            var dialog = new C3ConfirmDialog("@customgame.btn.leaveroom", "@ui.multiplayer.leave_room_first",
                "@customgame.btn.leaveroom", "@btn.cancel");
            leaving = dialog;
            dialog.Cancelled += CloseLeaving;
            dialog.Confirmed += () =>
            {
                CloseLeaving();
                // A room that ended meanwhile needs no leaving.
                if (leaves || room == null)
                {
                    action();
                    return;
                }

                afterLeaving = action;
                room.Leave();
            };
            dialog.Open(this);
        }
        public event Action? SettingsRequested;
        public event Action? AddonsRequested;
        public event Action? RefreshRequested;

        private void ConfirmSignOut()
        {
            if (signingOut != null) return;
            var confirm = new C3ConfirmDialog("@ui.multiplayer.sign_out", "@ui.multiplayer.sign_out_confirm",
                "@ui.multiplayer.sign_out", "@btn.cancel") { name = "sign-out-confirm" };
            signingOut = confirm;
            void Close()
            {
                confirm.RemoveFromHierarchy();
                signingOut = null;
            }
            confirm.Cancelled += Close;
            confirm.Confirmed += () =>
            {
                Close();
                SignOutRequested?.Invoke();
            };
            confirm.Open(this);
        }

        // The mode the player switched to; the owner starts listing its rooms.
        public event Action<C3MultiplayerMode>? ModeChanged;

        // Game name, password (empty: an open room).
        public event Action<string, string>? CreateRequested;

        // The room and the password the player gave (empty when none is asked).
        public event Action<C3MultiplayerRoom, string>? JoinRequested;

        // A started watchable room and the password the spectator gave (empty when none is asked).
        public event Action<C3MultiplayerRoom, string>? WatchRequested;

        // Address, port, password.
        public event Action<string, ushort, string>? JoinAddressRequested;

        // A global chat line.
        public event Action<string>? ChatSubmitted;

        // Create Game's suggestion.
        public string DefaultGameName { get; set; } = string.Empty;
        public IReadOnlyList<C3MultiplayerRoom> VisibleRooms => listed;
        public C3MultiplayerMode Mode => mode;
        internal bool ShowVersionColumn => mode == C3MultiplayerMode.Online && showVersionColumn;

        private C3ControlsRoot Host => GetFirstAncestorOfType<C3ControlsRoot>()
            ?? throw new InvalidOperationException("The multiplayer screen needs a C3ControlsRoot.");

        private C3MultiplayerRoom? Selected => table.selectedIndex >= 0 && table.selectedIndex < listed.Count
            ? listed[table.selectedIndex]
            : null;

        public void ShowRooms(IReadOnlyList<C3MultiplayerRoom> value)
        {
            if (this.Q("connecting").style.display.value == DisplayStyle.Flex) ShowPage();
            rooms = value;
            roomsKnown = true;
            Refresh();
        }

        public void ShowUsers(IReadOnlyList<C3MultiplayerUser> users) => community.ShowUsers(users);

        // The room the player is in, in the window's place, until the menu
        // opens a new screen. Its own close button would only leave it.
        public void ShowRoom(C3LobbyRoomScreen value, string? key)
        {
            CloseLeaving();
            afterLeaving = null;
            roomKey = key;
            CloseOverlay();
            notice.Show(string.Empty);
            room?.RemoveFromHierarchy();
            room = value;
            // Leaving is the room's Leave button and the card's: Escape never leaves.
            C3Modal roomWindow = room.Q<C3Modal>("window");
            roomWindow.ShowClose = false;
            roomWindow.CanDismiss = () => false;
            room.WidthFitted += Fit;
            room.ActionsHost = this.Q("room-actions");
            room.Invitation = mode == C3MultiplayerMode.Online && key != null
                ? text.Key("ui.lobby.invite.text", "Let's play C3! In the game press Multiplayer and enter my room.") : null;
            this.Q<C3Button>("leave-room").Caption = room.LeavingCloses ? "@customgame.btn.closeroom" : "@customgame.btn.leaveroom";
            workspace.Add(room);
            PresentRoom(true);
        }

        // The room is gone: the room list stays, and what the player left it for goes on.
        public void CloseRoom()
        {
            if (room == null) return;
            // A room that ends on its own takes the question about leaving it along.
            CloseLeaving();
            room?.RemoveFromHierarchy();
            this.Q("room-actions").Clear();
            room = null;
            roomKey = null;
            ShowPage();
            Action? next = afterLeaving;
            afterLeaving = null;
            next?.Invoke();
        }

        private void CloseLeaving()
        {
            leaving?.RemoveFromHierarchy();
            leaving = null;
        }

        // The room, or the room list with the room card in the nav panel.
        private void PresentRoom(bool shown)
        {
            this.Q("connecting").style.display = DisplayStyle.None;
            this.Q("sign-in").style.display = DisplayStyle.None;
            roomShown = shown && room != null;
            if (room != null) room.style.display = roomShown ? DisplayStyle.Flex : DisplayStyle.None;
            window.style.display = roomShown ? DisplayStyle.None : DisplayStyle.Flex;
            ShowNavigation();
            PlaceCommunity(strip: true);
            this.Q<Label>("room-name").text = room?.GameName ?? string.Empty;
            Fit();
        }

        // The nav panel's buttons for what shows: the room list's, or the
        // room's own, with the way back to it while the player browses.
        private void ShowNavigation()
        {
            bool browsing = window.style.display.value != DisplayStyle.None;
            // In a room, the way back to it stands where a new one is made.
            this.Q("browse-actions").style.display = browsing && room == null ? DisplayStyle.Flex : DisplayStyle.None;
            this.Q("current-mode").style.display = roomShown ? DisplayStyle.Flex : DisplayStyle.None;
            sidebar.Q("back").style.display = roomShown ? DisplayStyle.None : DisplayStyle.Flex;
            // The room has its own at its bottom.
            this.Q("leave-room").style.display = room != null && !roomShown ? DisplayStyle.Flex : DisplayStyle.None;
            foreach (string elsewhere in new[] { "join-ip", "account-lines" })
                this.Q(elsewhere).style.display = roomShown ? DisplayStyle.None : DisplayStyle.Flex;
            this.Q("switch-mode").style.display = roomShown || lanOnly ? DisplayStyle.None : DisplayStyle.Flex;
            this.Q("room-card").style.display = room != null ? DisplayStyle.Flex : DisplayStyle.None;
            this.Q("return-room").style.display = roomShown ? DisplayStyle.None : DisplayStyle.Flex;
            this.Q("room-actions").style.display = roomShown ? DisplayStyle.Flex : DisplayStyle.None;
            // C3Flex resolves visible children after UI Toolkit applies display changes.
            schedule.Execute(() =>
            {
                this.Q<C3Flex>("nav-groups").Gap = C3Space.Gap;
                this.Q<C3Flex>("nav-buttons").Gap = C3Space.Gap;
                this.Q<C3Flex>("room-card").Gap = C3Space.Gap;
                this.Q<C3Flex>("room-actions").Gap = C3Space.Gap;
            });
        }

        internal C3OnlineCommunity Community => community;
        internal C3ChatMenu Moderation => community.Moderation;
        internal bool ChatExpanded => community.Open;
        internal event Action ChatCollapsed
        {
            add => community.Collapsed += value;
            remove => community.Collapsed -= value;
        }

        internal void DeleteChat(long id) => community.DeleteMessage(id);
        internal void AddChat(C3CommunityMessage line, bool notify) => community.AddMessage(line, notify);

        public void AddChat(string sender, string text, long at = 0, bool notify = false, bool markdown = false,
            bool announcement = false, long messageId = 0, string? accountId = null) =>
            community.AddMessage(sender, text, at, notify, markdown, announcement, messageId, accountId);
        public void AddChatNotice(Func<string> message) => community.AddNotice(message);
        public void AddChatNotice(string markdown) => community.AddNotice(markdown);
        // A transcript replaces the shown one.
        public void SetChat(IEnumerable<C3CommunityMessage> messages) => community.SetMessages(messages);

        // A build without online play browses the LAN only.
        public void BrowseLanOnly()
        {
            lanOnly = true;
            this.Q<C3Button>("switch-mode").style.display = DisplayStyle.None;
        }

        private bool lanOnly;

        public void ShowStatus(string text, string? details = null)
        {
            if (this.Q("connecting").style.display.value == DisplayStyle.Flex) ShowPage();
            notice.Show(text, details);
        }

        public void ShowProgress(string text) => ShowConnectionState(text, retry: false);

        internal void ShowOfflineChat(IEnumerable<C3CommunityMessage> messages)
        {
            communitySlot.style.display = DisplayStyle.Flex;
            community.SetMessages(messages);
        }

        // Entering a room: a progress paper over the list, which stays as it
        // is (a list update must not swap it back in), until ShowRoom.
        public void ShowEntering(string text, Action? cancel = null) => notice.Show(text, progress: true, cancel: cancel);

        public void ShowConnectionError(string text) => ShowConnectionState(text, retry: true);

        private void ShowConnectionState(string text, bool retry)
        {
            ShowPage();
            notice.Hide();
            window.style.display = DisplayStyle.None;
            this.Q("connecting").style.display = DisplayStyle.Flex;
            ShowNavigation();
            PlaceCommunity(strip: false);
            C3UiText.Literal(this.Q<Label>("connection-message"), text);
            this.Q("connection-retry").style.display = retry ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private C3Select Filter(string name, string first, IEnumerable<string> choices)
        {
            C3Select select = this.Q<C3Select>(name);
            select.choices = new[] { first }.Concat(choices).ToList();
            select.SetValueWithoutNotify(first);
            select.RegisterValueChangedCallback(_ => Refresh());
            return select;
        }

        private void Localize()
        {
            this.Q<C3Button>("current-mode").Caption = "@ui.multiplayer.other_rooms";
            this.Q<C3Button>("switch-mode").Caption = mode == C3MultiplayerMode.Online ? "@ui.multiplayer.by_lan" : "@ui.multiplayer.by_internet";
            // A room beside the column has a "back" of its own.
            sidebar.Q<C3Button>("back").Caption = "@ui.multiplayer.back";
            PresentAccount();
            ShowFilters();
            window.Title = mode == C3MultiplayerMode.Lan ? "@ui.multiplayer.title" : "@ui.multiplayer.window";
            C3UiText.Apply(hideFull.labelElement, "@ui.multiplayer.hide_full", text);
            C3UiText.Apply(hidePassword.labelElement, "@ui.multiplayer.hide_password", text);
            search.Q<TextField>().textEdition.placeholder = text.Translate("@ui.multiplayer.search");
            community.Localize();
            ShowCounts();
        }

        private void ShowCounts()
        {
            this.Q<Label>("rooms-shown").text = (listed.Count == rooms.Count ? text.Key("ui.multiplayer.rooms_count", "Rooms: %total%")
                    : text.Key("ui.multiplayer.rooms_filtered", "Rooms: %shown% of %total%"))
                .Replace("%shown%", listed.Count.ToString()).Replace("%total%", rooms.Count.ToString());
            community.ShowRoomCount(rooms.Count);
            Label empty = this.Q<Label>("rooms-empty");
            empty.style.display = roomsKnown && listed.Count == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            empty.text = rooms.Count == 0
                ? text.Key("ui.multiplayer.empty", "No open rooms now. Create your own with the button on the right.")
                : text.Key("ui.multiplayer.empty_filtered", "The search or the filters hide every room.");
        }

        private void PreferencesChanged()
        {
            Localize();
            Fit();
        }

        private void Refresh()
        {
            ShowFilters();
            C3MultiplayerRoom? selected = Selected;
            string query = search.value.Trim();
            bool settingsFiltered = mapType.index > 0 || size.index > 0 || resources.index > 0 || peace.index > 0;
            listed = rooms.Where(room =>
                (!room.Incompatible || !settingsFiltered) &&
                (mapType.index <= 0 || mapType.value == C3MatchChoices.Label(presets, room.Map, C3MatchChoices.TerrainType)) &&
                (size.index <= 0 || size.value == C3MatchChoices.Label(presets, room.Map, C3MatchChoices.MapSize)) &&
                (resources.index <= 0 || Chosen(presets.Resources, resources, room.Resources)) &&
                (peace.index <= 0 || Chosen(presets.PeaceTimes, peace, room.PeaceTime)) &&
                (playerCount.index <= 0 || room.Players == playerCount.index) &&
                (!hideFull.value || !room.Full || room.Watchable) &&
                (!hidePassword.value || !room.Password) &&
                (room.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 text.StreamerNames.Display(room.Host, process.Settings.Current).Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
            table.SetRows(listed, new C3TableColumn<C3MultiplayerRoom>(() => new Label(), 600, RoomRow) { Alignment = Align.Stretch });
            int index = selected == null ? -1 : listed.FindIndex(room => room.Key == selected.Key);
            if (index >= 0) table.Select(index);
            ShowCounts();
        }

        // Why the selected room cannot be joined; null when it can.
        internal string? JoinBlock(C3MultiplayerRoom room) =>
            room.Joinable ? null
            : room.BuildRefused || room.OtherBuild != null && room.Incompatible ? OtherBuildText(room)
            : room.Incompatible ? text.Key("ui.multiplayer.incompatible", "Incompatible")
            : room.HostReconnecting ? text.Key("ui.multiplayer.join_blocked.host_away", "The host is away. Wait until they are back.")
            : room.Started ? text.Key("ui.multiplayer.join_blocked.started", "The match has already started.")
            : text.Key("ui.lobby.rejected.full", "The room is full.");

        // Why the selected room cannot be watched; null when it can.
        internal string? WatchBlock(C3MultiplayerRoom room) =>
            room.Watchable ? null
            : room.BuildRefused || room.OtherBuild != null && room.Incompatible ? OtherBuildText(room)
            : room.Incompatible ? text.Key("ui.multiplayer.incompatible", "Incompatible")
            : room.HostReconnecting ? text.Key("ui.multiplayer.join_blocked.host_away", "The host is away. Wait until they are back.")
            : !room.Started ? text.Key("ui.multiplayer.watch_blocked.not_started", "Wait until the match starts.")
            : text.Key("ui.multiplayer.watch_blocked.disabled", "This match does not allow external spectators.");

        internal string RoomTooltip(C3MultiplayerRoom room)
        {
            var lines = new List<string>();
            if (room.OtherBuild != null) lines.Add(OtherBuildText(room));
            else if (!ShowVersionColumn && room.Version.Length != 0)
                lines.Add($"{text.Key("ui.multiplayer.game_version", "Game version")}: {room.Version}");
            if (room.RequiredAddons.Count != 0)
                lines.Add(text.Key("ui.multiplayer.required_addons", "Required addons: %addons%")
                    .Replace("%addons%", string.Join(", ", room.RequiredAddons)));
            return lines.Count != 0 ? string.Join("\n", lines) : string.Empty;
        }

        internal string OtherBuildText(C3MultiplayerRoom room)
        {
            string version = room.Version.Length != 0 ? room.Version : (room.OtherBuild ?? string.Empty);
            string text = this.text.Key("ui.multiplayer.other_version",
                    "This room runs a different game version (%version%).")
                .Replace("%version%", version);
            return room.BuildRefused
                ? text + " " + this.text.Key("ui.multiplayer.other_version_refused", "This game version cannot join it.")
                : text;
        }

        internal C3Image Flag(int color)
        {
            var flag = new C3Image
            {
                Source = "hud-material://customgame.flag.2",
                BackgroundSize = C3BackgroundSize.Stretch,
                Tint = C3Objects.C3PlayerColors.FlagOf(process, color)
            };
            flag.AddToClassList("c3-multiplayer-flag");
            return flag;
        }

        // What a map filter lists: the labels the generators' fields of
        // that id give their values, a label once.
        private IEnumerable<string> MapChoices(string field) => presets.Generators
            .SelectMany(generator => generator.Find(field)?.Values ?? Array.Empty<C3SettingChoice>()).Select(value => value.Label).Distinct();

        // Whether a filter's chosen row is the room's value.
        private static bool Chosen<T>(C3PresetList<T> list, C3Select filter, string value) where T : C3MatchPreset =>
            filter.index - 1 < list.Count && list.Find(value) == list.Rows[filter.index - 1];

        private static string Lower(string value) => value.Length == 0 ? value : char.ToLower(value[0]) + value[1..];

        // A room in two lines: what it is and what is played there, how many are
        // in it and what it is doing, and its button; a button that is off
        // stands under its reason.
        private VisualElement RoomRow(C3MultiplayerRoom room)
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Panel,
                Padding = new C3Insets(C3Space.None, C3Space.Inset) };
            row.style.height = RoomRowHeight - 4;
            Label Line(string content, Color color, float size)
            {
                var label = new Label(content) { enableRichText = false };
                label.style.marginLeft = label.style.marginRight = label.style.marginTop = label.style.marginBottom = 0;
                label.style.paddingLeft = label.style.paddingRight = label.style.paddingTop = label.style.paddingBottom = 0;
                label.style.fontSize = size;
                label.style.color = color;
                return label;
            }

            var words = new VisualElement();
            words.style.flexGrow = 1;
            words.style.flexShrink = 1;
            words.style.flexBasis = 0;
            words.style.minWidth = 0;
            var first = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            first.Add(Flag(room.HostColor));
            first.Add(Line(room.Name, C3MenuParts.Bright, 20));
            foreach (string? mark in new[]
                     {
                         room.Password ? text.Key("ui.multiplayer.needs_password", "password needed") : null,
                         room.Cheats ? text.Key("ui.cheats.title", "Cheats") : null,
                         room.RequiredAddons.Count > 0 ? text.Key("ui.multiplayer.needs_addons", "with addons") : null
                     })
                if (mark != null) first.Add(Line(mark, C3MenuParts.Busy, 15));
            words.Add(first);
            string host = text.StreamerNames.Display(room.Host, process.Settings.Current) ?? room.Host;
            var facts = new List<string>();
            if (!room.Name.Contains(host, StringComparison.Ordinal)) facts.Add(text.Key("ui.multiplayer.hosted_by", "host %name%").Replace("%name%", host));
            if (!room.Incompatible)
            {
                string peaceTime = text.Translate(C3MatchChoices.Label(presets.PeaceTimes, room.PeaceTime));
                facts.AddRange(new[]
                {
                    text.Translate(C3MatchChoices.Label(presets, room.Map, C3MatchChoices.TerrainType)),
                    Lower(text.Translate(C3MatchChoices.Label(presets, room.Map, C3MatchChoices.MapSize))),
                    text.Key("ui.multiplayer.start_resources", "resources: %amount%").Replace("%amount%",
                        Lower(text.Translate(C3MatchChoices.Label(presets.Resources, room.Resources)))),
                    peaceTime.Length == 0 ? peaceTime : text.Key("ui.multiplayer.peace", "peace: %time%").Replace("%time%", Lower(peaceTime))
                });
            }
            if (ShowVersionColumn && room.Version.Length > 0) facts.Add(room.Version);
            Label about = Line(string.Join(", ", facts.Where(fact => fact.Length > 0)), C3MenuParts.Quiet, 16);
            about.style.marginTop = 4;
            words.Add(about);
            row.Add(words);

            bool own = this.room != null && (roomKey != null ? room.Key == roomKey
                : room.Name == this.room.GameName && room.Host == this.room.HostName);
            string? block = own || room.Joinable || room.Watchable ? null : room.Started ? WatchBlock(room) : JoinBlock(room);
            var state = new VisualElement();
            state.style.alignItems = Align.FlexEnd;
            state.style.flexShrink = 0;
            state.style.maxWidth = 250;
            string count = text.Key("ui.multiplayer.seats", "%players% of %seats%").Replace("%players%", room.Players.ToString())
                .Replace("%seats%", room.Capacity.ToString());
            if (room.Ping is { } ping) count += ", " + text.Key("ui.multiplayer.ping", "ping %ping%").Replace("%ping%", ping.ToString());
            state.Add(Line(count, room.Ping is >= 150 ? C3MenuParts.Busy : C3MenuParts.Bright, 18));
            Label doing = Line(block ?? (room.HostReconnecting ? text.Key("ui.multiplayer.host_reconnecting", "Host reconnecting")
                    : room.Started ? text.Key("ui.multiplayer.room_playing", "In game")
                    : room.Full ? text.Key("ui.multiplayer.full", "Full")
                    : text.Key("ui.multiplayer.room_waiting", "In lobby")),
                block != null ? C3MenuParts.Bad : room.Started ? C3MenuParts.Busy : C3MenuParts.Good, 15);
            doing.style.whiteSpace = WhiteSpace.Normal;
            doing.style.unityTextAlign = TextAnchor.MiddleRight;
            state.Add(doing);
            row.Add(state);

            bool watches = !own && room is { Watchable: true, Joinable: false };
            var act = new C3Button(own ? "@ui.multiplayer.return" : watches ? "@ui.load_game.watch" : "@ui.multiplayer.enter")
                { name = watches ? "watch" : "join", Size = C3ButtonSize.Small };
            act.SetEnabled(own || room.Joinable || room.Watchable);
            act.clicked += () =>
            {
                int at = listed.IndexOf(room);
                if (at < 0) return;
                table.Select(at);
                if (watches) OutOfRoom(WatchSelected);
                else JoinOrReturn();
            };
            row.Add(act);
            string tip = RoomTooltip(room);
            if (tip.Length != 0) row.tooltip = tip;
            return row;
        }

        // The old room's window fits its content: the workspace centres it.
        private void Fit() => sidebar.WindowWidth = roomShown ? room?.FittedWidth : null;

        // The window and the chat at the 1920x1080 design's scale.
        private void Arrange(float scale, Vector2 windowSize)
        {
            window.DesignSize = windowSize;
            if (room?.Q<C3Modal>("window") is { } roomWindow)
                roomWindow.DesignSize = new Vector2(room.FittedWidth ?? windowSize.x, windowSize.y);
            communitySlot.style.left = (contentRect.width - ChatWidth * scale) / 2;
            communitySlot.style.scale = new Scale(new Vector2(scale, scale));
        }

        public void SwitchMode(C3MultiplayerMode value)
        {
            filtersShown = false;
            CloseOverlay();
            notice.Show(string.Empty);
            bool changed = mode != value;
            mode = value;
            PresentAccount();
            rooms = Array.Empty<C3MultiplayerRoom>();
            roomsKnown = false;
            ShowStatus(string.Empty);
            ShowPage();
            Refresh();
            Fit();
            if (changed) ModeChanged?.Invoke(mode);
        }

        // The player chose to sign in: the owner opens the coordinator's page.
        public event Action? SignInRequested;

        // Open the sign-in page in the browser again.
        public event Action? SignInReopenRequested;

        public event Action? SignInCancelled;
        public event Action? SignOutRequested;
        public event Action? AccountRequested;

        public string? AccountNickname
        {
            set
            {
                accountNickname = value;
                C3UiText.Literal(this.Q<C3Button>("account").Q<Label>("caption"), text.StreamerNames.Display(value ?? string.Empty, process.Settings.Current));
                PresentAccount();
            }
        }

        // The coordinator's pages open in the browser.
        public event Action<C3OnlinePage>? PageRequested;

        // Which of them it has for this player.
        public void ShowPages(bool table, bool matches, bool signIn)
        {
            pages = (table, matches, signIn);
            PresentAccount();

        }

        private void PresentAccount()
        {
            bool online = signedIn && mode == C3MultiplayerMode.Online;
            static DisplayStyle If(bool shown) => shown ? DisplayStyle.Flex : DisplayStyle.None;
            tablePage.style.display = If(pages.Table && mode == C3MultiplayerMode.Online);
            matchesPage.style.display = If(pages.Matches && mode == C3MultiplayerMode.Online);
            signInPage.style.display = If(pages.SignIn && mode == C3MultiplayerMode.Online);
            community.AccountNickname = online ? accountNickname : null;
            this.Q("account").style.display = online && !string.IsNullOrEmpty(accountNickname)
                ? DisplayStyle.Flex : DisplayStyle.None;
            this.Q("sign-out").style.display = online ? DisplayStyle.Flex : DisplayStyle.None;
            C3MenuParts.Say(accountNote, mode != C3MultiplayerMode.Online ? null
                : online ? text.Key("ui.multiplayer.account", "Account:")
                : text.Key("ui.multiplayer.no_account", "You play without an account. That is fine."));
        }

        // Sign out shows while a session for the coordinator is kept.
        public bool SignedIn
        {
            set
            {
                signedIn = value;
                if (!value) AccountNickname = null;
                PresentAccount();
                schedule.Execute(() => this.Q<C3Flex>("account-lines").Gap = C3Space.Hairline);
            }
        }

        // The coordinator's own sign-in text in Markdown, in place of the built-in one.
        public string? SignInText { get; set; }

        public bool AccountSetupPending { get; set; }

        // The coordinator's sign-in image over the text; null leaves no room for one.
        public void ShowSignInArt(Texture2D? art)
        {
            Image image = this.Q<Image>("sign-in-art");
            image.image = art;
            image.style.display = art == null ? DisplayStyle.None : DisplayStyle.Flex;
            if (art != null) image.style.height = Mathf.Min(SignInArtHeight, SignInArtWidth * art.height / (float)art.width);
        }

        private const float SignInArtWidth = 576;
        private const float SignInArtHeight = 324;

        // The coordinator requires signing in: the sign-in view takes the
        // rooms' place. error: why the last try failed.
        public void ShowSignIn(string? error = null) => PresentSignIn(waiting: false, error, null);

        // The browser is open; the game waits for the player to finish there.
        // userCode: the device code the browser asks the player to match.
        public void ShowSignInWaiting(string? userCode = null) => PresentSignIn(waiting: true, null, userCode);

        public void HideSignIn() => ShowPage();

        private void PresentSignIn(bool waiting, string? error, string? userCode)
        {
            ShowPage();
            window.style.display = DisplayStyle.None;
            this.Q("sign-in").style.display = DisplayStyle.Flex;
            ShowNavigation();
            // No chat for a player the coordinator has not let in.
            PlaceCommunity(strip: false);
            Label message = this.Q<Label>("sign-in-message");
            if (AccountSetupPending)
                message.text = C3TextMarkup.Escape(waiting
                    ? text.Key("ui.multiplayer.setup_waiting", "Finish account setup in your browser, then return to the game.")
                    : text.Key("ui.multiplayer.setup_required", "Choose and confirm your account nickname in the browser before playing online."));
            else if (!waiting && SignInText != null)
                message.text = C3TextMarkup.Markdown(SignInText, C3TextColors.InkLink);
            else
                message.text = C3TextMarkup.Escape(waiting
                    ? text.Key("ui.multiplayer.sign_in_waiting", "Finish signing in in your browser, then return to the game.")
                    : text.Key("ui.multiplayer.sign_in_required", "This server requires signing in."));
            this.Q<C3Button>("sign-in-start").Caption = AccountSetupPending
                ? "@ui.multiplayer.setup_continue" : "@ui.multiplayer.sign_in_telegram";
            Label code = this.Q<Label>("sign-in-code");
            // In groups of four, as 5BW5 6B4B.
            code.text = userCode == null ? string.Empty
                : System.Text.RegularExpressions.Regex.Replace(userCode, ".{4}(?!$)", "$0 ");
            code.style.display = userCode == null ? DisplayStyle.None : DisplayStyle.Flex;
            Label failure = this.Q<Label>("sign-in-error");
            failure.text = error ?? string.Empty;
            failure.style.display = error == null ? DisplayStyle.None : DisplayStyle.Flex;
            this.Q("sign-in-start").style.display = waiting ? DisplayStyle.None : DisplayStyle.Flex;
            this.Q("sign-in-waiting").style.display = waiting ? DisplayStyle.Flex : DisplayStyle.None;
            schedule.Execute(() => this.Q<C3Flex>("sign-in-layout").Gap = C3Space.Block);
        }

        private void ShowPage()
        {
            CloseOverlay();
            PresentRoom(false);
            schedule.Execute(() =>
            {
                this.Q<C3Flex>("main").Gap = C3Space.Block;
                this.Q<C3Flex>("upper").Gap = C3Space.Block;
            });
            Localize();
            Fit();
        }
    }
}
