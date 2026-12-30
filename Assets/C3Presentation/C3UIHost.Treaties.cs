// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Menu;
using C3World;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // Treaties in the match: the strip that asks and counts, the window that
    // offers, the question before a betrayal and the lines that tell of all.
    public sealed partial class C3UIHost
    {
        private C3ClientSession? treatyClient;
        private C3TreatyModel? treatyModel;
        private C3TreatyStrip? treatyStrip;
        private C3TreatyDialog? treatyDialog;
        private C3ConfirmDialog? treatyQuestion;

        private void UpdateTreaties()
        {
            C3ClientSession? client = MatchClient();
            if (client != treatyClient)
            {
                CloseTreaties();
                if (treatyClient != null) treatyClient.Control.TreatiesChanged -= OnTreatiesChanged;
                treatyClient = client;
                if (client == null) return;
                client.Control.TreatiesChanged += OnTreatiesChanged;
            }
            if (client?.Control.Treaties is not { Enabled: true } state || controls == null) return;
            if (treatyStrip == null || treatyStrip.parent != controls)
            {
                treatyStrip?.RemoveFromHierarchy();
                treatyModel = ModelOf(client);
                treatyModel.State = state;
                treatyStrip = new C3TreatyStrip(process, session.Text, treatyModel);
                // Under every menu and window.
                controls.Insert(0, treatyStrip);
                treatyStrip.Refresh(true);
            }
            treatyStrip.Refresh(gameMenu == null && treatyDialog == null && result == null && statistics == null &&
                !session.Flow.Transitioning);
        }

        // A treaty window makes sense for a player still in a match whose
        // rules allow treaties.
        private bool TreatiesOpenable => MatchClient() is { } client && client.Control.Treaties is { Enabled: true } &&
            client.PrimarySlot.IsValid && client.Players.Result == C3PlayerResult.Playing && treatyModel != null;

        private C3TreatyModel ModelOf(C3ClientSession client) => new()
        {
            Own = client.PrimarySlot.Value,
            Name = slot => TreatyName(client, slot),
            Stock = kind => HeldResource(client, kind),
            Send = command => client.Control.SendTreaty(command),
            Betray = treaty => AskBetrayal(client, treaty),
            Open = OpenTreaties
        };

        private string TreatyName(C3ClientSession client, uint slot)
        {
            foreach (WorldParticipant participant in client.Bootstrap?.Blueprint.Participants ?? Array.Empty<WorldParticipant>())
                if (participant.SlotId.Value == slot)
                    return session.Text.PlayerName(client.Roster, participant.SlotId, participant.DisplayName, process.Settings.Current);
            return "?";
        }

        private void OnTreatiesChanged(C3TreatyState state)
        {
            if (treatyModel != null) treatyModel.State = state;
            if (MatchHud() is not { } hud || treatyClient is not { } client) return;
            C3UiText text = session.Text;
            foreach (C3TreatyNotice notice in state.Notices)
            {
                (string key, string fallback) = notice.Kind switch
                {
                    C3TreatyNoticeKind.Offered => ("offered", "%name% offers %other% peace for %value% min"),
                    C3TreatyNoticeKind.Refused => ("refused", "%name% refuses the peace; the stakes are returned"),
                    C3TreatyNoticeKind.Withdrawn => ("withdrawn", "%name% withdraws the offer of peace; the stakes are returned"),
                    C3TreatyNoticeKind.Expired => ("expired", "The offer of peace lapsed; the stakes are returned"),
                    C3TreatyNoticeKind.Signed => ("signed", "Peace for %value% min: %name% and %other%"),
                    C3TreatyNoticeKind.EndsSoon => ("ends_soon", "The peace of %name% and %other% ends in %time%"),
                    C3TreatyNoticeKind.EndedStake => ("ended_stake", "Peace over: %name% and %other%. The coin returned the stakes, the savings are gone"),
                    C3TreatyNoticeKind.EndedPot => ("ended_pot", "Peace over: %name% and %other%. The coin returned the savings, the stakes are gone"),
                    C3TreatyNoticeKind.BreakDeclared => ("declared", "%name% ends the peace with %other%: war in %time%"),
                    C3TreatyNoticeKind.BetrayedLucky => ("betrayed_lucky", "Betrayal! %name% broke the treaty with %other% and was lucky: the coin gave everything back"),
                    C3TreatyNoticeKind.BetrayedUnlucky => ("betrayed_unlucky", "Betrayal! %name% broke the treaty with %other% and lost the stake and the savings"),
                    C3TreatyNoticeKind.Dropped => ("dropped", "The offer of peace is off: it is no longer possible. The stakes are returned"),
                    C3TreatyNoticeKind.LoneRival => ("lone_rival", "One rival is left: the peace of %name% and %other% ends in %time%"),
                    C3TreatyNoticeKind.NotEnough => ("not_enough", "Not enough resources for the stake or the tribute"),
                    C3TreatyNoticeKind.TooSoon => ("too_soon", "A new offer is possible in %time%"),
                    _ => ("not_possible", "This treaty is not possible now")
                };
                string line = text.Key("ui.treaty.notice." + key, fallback)
                    .Replace("%value%", notice.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Replace("%time%", C3TreatyCards.Time(notice.Value))
                    .Replace("%name%", TreatyName(client, notice.Slot)).Replace("%other%", TreatyName(client, notice.Other));
                if (treatyModel != null) treatyModel.News = line;
                hud.Notify(line, notice.Kind is C3TreatyNoticeKind.Signed or C3TreatyNoticeKind.Withdrawn or C3TreatyNoticeKind.Expired or C3TreatyNoticeKind.Dropped or
                    C3TreatyNoticeKind.Refused ? C3NotificationKind.Notice : C3NotificationKind.Warning);
            }
        }

        // The window over the match, which plays on.
        internal void OpenTreaties()
        {
            if (!TreatiesOpenable || treatyDialog != null || session.Flow.Transitioning || SettingsOpen || controls == null) return;
            ContinueGame();
            treatyModel!.News = string.Empty;
            treatyDialog = new C3TreatyDialog(process, session.Text, treatyModel!);
            treatyDialog.Closed += CloseTreatyDialog;
            controls.Add(treatyDialog);
        }

        private void CloseTreatyDialog()
        {
            treatyDialog?.RemoveFromHierarchy();
            treatyDialog = null;
        }

        private void CloseTreaties()
        {
            CloseTreatyDialog();
            treatyQuestion?.RemoveFromHierarchy();
            treatyQuestion = null;
            treatyStrip?.RemoveFromHierarchy();
            treatyStrip = null;
            treatyModel = null;
        }

        // An attack order on this country's object would break a truce: asks,
        // and says whether it did.
        internal bool AskBetrayal(uint slot)
        {
            if (MatchClient() is not { } client || client.Control.Treaties is not { } state || !client.PrimarySlot.IsValid) return false;
            ulong own = C3Treaties.Bit(client.PrimarySlot.Value);
            C3TreatyView? treaty = state.Treaties.Find(each => each.InForce && each.Involves(own) &&
                (each.OtherSide(own) & C3Treaties.Bit(slot)) != 0);
            if (treaty == null) return false;
            AskBetrayal(client, treaty);
            return true;
        }

        private void AskBetrayal(C3ClientSession client, C3TreatyView treaty)
        {
            if (treatyQuestion != null || controls == null) return;
            ulong side = treaty.SideOf(C3Treaties.Bit(client.PrimarySlot.Value));
            C3UiText text = session.Text;
            treatyQuestion = new C3ConfirmDialog("@ui.treaty.betray.title",
                text.Key("ui.treaty.betray.message", "War starts at once. A coin decides: your side gets back all it put in or loses it all: %stake%. " +
                        "The other side takes back its own. Everyone sees you marked a traitor for 10 minutes.")
                    .Replace("%stake%", C3TreatyCards.Total(text, treaty.Stakes.Concat(treaty.Pots)
                        .Where(stake => (side & C3Treaties.Bit(stake.Slot)) != 0))),
                "@ui.treaty.betray", "@btn.cancel") { name = "treaty-question", TextWidth = 380 };
            void Close()
            {
                treatyQuestion?.RemoveFromHierarchy();
                treatyQuestion = null;
            }
            treatyQuestion.Confirmed += () =>
            {
                client.Control.SendTreaty(C3TreatyCommand.Answer(C3TreatyActionKind.Betray, treaty.Id));
                Close();
            };
            treatyQuestion.Cancelled += Close;
            treatyQuestion.Open(controls);
        }
    }
}
