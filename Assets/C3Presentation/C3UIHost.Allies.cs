// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Menu;
using C3UI.Screens.UnitControl;
using C3Replication;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // The allies' tab at the edge of the match, and the requests between allies.
    public sealed partial class C3UIHost
    {
        private C3ClientSession? allyClient;
        private C3AlliesPanel? allyPanel;
        // Requests this player has answered: the server's next word takes
        // them off, and until then a second press must not send twice.
        private readonly HashSet<uint> allyAnswered = new();

        private void UpdateAllies()
        {
            C3ClientSession? client = MatchClient();
            if (client != allyClient)
            {
                CloseAllies();
                if (allyClient != null) allyClient.Control.AlliesChanged -= OnAlliesChanged;
                allyClient = client;
                if (client == null) return;
                client.Control.AlliesChanged += OnAlliesChanged;
            }
            if (client == null || MatchHud()?.AlliesSlot is not { } slot) return;
            if (allyPanel == null || allyPanel.parent != slot)
            {
                allyPanel?.RemoveFromHierarchy();
                allyPanel = new C3AlliesPanel(session.Text, AlliesModelOf(client));
                slot.Add(allyPanel);
                if (client.Control.Allies is { } known) allyPanel.Show(known);
            }
            bool shown = client.Control.Allies is { Enabled: true } && !process.Settings.HelpersOff && result == null &&
                statistics == null && !session.Flow.Transitioning;
            allyPanel.SetShown(shown);
            MatchHud()!.ShowAllies(shown);
            if (shown && !MatchHud()!.IsTypingBlocked && process.Hotkeys.Pressed("interface:allies")) allyPanel.Toggle();
        }

        private void CloseAllies()
        {
            allyPanel?.RemoveFromHierarchy();
            allyPanel = null;
            allyAnswered.Clear();
        }

        private C3AlliesModel AlliesModelOf(C3ClientSession client) => new()
        {
            Own = client.PrimarySlot.Value,
            Key = () => process.Hotkeys.Hint("interface:allies") ?? string.Empty,
            Name = slot => TreatyName(client, slot),
            Color = slot => AllyColor(client, slot),
            Stock = kind => HeldResource(client, kind),
            Ask = (slot, kind, amount) => client.Control.SendAlly(C3AllyCommand.Ask(slot, kind, amount)),
            Withdraw = request => client.Control.SendAlly(C3AllyCommand.Answer(C3AllyActionKind.Withdraw, request.Id)),
            Refuse = request =>
            {
                if (allyAnswered.Add(request.Id))
                    client.Control.SendAlly(C3AllyCommand.Answer(C3AllyActionKind.Refuse, request.Id));
            },
            Give = request =>
            {
                int amount = Math.Min(request.Amount, HeldResource(client, request.Resource));
                if (amount <= 0 || allyAnswered.Contains(request.Id) ||
                    client.Commands.SendResources(client.PrimarySlot,
                        new C3ResourceTransferCommand(new PlayerSlotId(request.From), request.Resource, amount)) !=
                    PlayerCommandSubmissionResult.Queued) return;
                allyAnswered.Add(request.Id);
                client.Control.SendAlly(C3AllyCommand.Answer(C3AllyActionKind.Give, request.Id));
            }
        };

        private Color AllyColor(C3ClientSession client, uint slot)
        {
            foreach (WorldParticipant participant in client.Bootstrap?.Blueprint.Participants ?? Array.Empty<WorldParticipant>())
                if (participant.SlotId.Value == slot) return C3Objects.C3PlayerColors.FlagOf(process, participant.Color);
            return Color.white;
        }

        private void OnAlliesChanged(C3AllyState state)
        {
            allyPanel?.Show(state);
            if (process.Settings.HelpersOff || MatchHud() is not { } hud || allyClient is not { } client) return;
            C3UiText text = session.Text;
            foreach (C3AllyNotice notice in state.Notices)
            {
                string line = notice.Kind switch
                {
                    C3AllyNoticeKind.Asked => text.Key("ui.allies.notice.asked", "%name% asks you for %amount% %resource%"),
                    C3AllyNoticeKind.Refused => text.Key("ui.allies.notice.refused", "%name% cannot send you %resource% now"),
                    _ => text.Key("ui.allies.notice.too_soon", "You can ask again in %amount% s")
                };
                hud.Notify(text.WithResource(line, UnitControlTooltips.ResourceLabel(text, notice.Resource))
                    .Replace("%amount%", notice.Value.ToString("#,0", C3AlliesPanel.Grouped))
                    .Replace("%name%", TreatyName(client, notice.Slot)), C3NotificationKind.Notice);
            }
        }
    }
}
