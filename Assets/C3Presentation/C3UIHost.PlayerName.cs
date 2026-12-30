// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using C3Runtime;
using C3UI.Controls;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // A player who never picked a name does so over the main menu, once. The
    // settings start with the system's user name, which others do not know and
    // online play may refuse.
    public sealed partial class C3UIHost
    {
        private C3ConfirmDialog? namePaper;
        // Answered, or put off until the game next starts.
        private bool nameSettled;

        // Its presence in the player's data folder says the player confirmed
        // a name, which may well be the system's.
        private string NamePickedFile => Path.Combine(process.UserData.Root, "player-name-picked");

        private void AskPlayerName()
        {
            if (nameSettled || namePaper?.panel != null || controls == null || mainMenu?.parent != controls ||
                session.Match.Current != null || session.Flow.Transitioning || disclaimer?.parent != null ||
                pendingLink != null || linkPaper?.panel != null || Application.isBatchMode ||
                process.Config.Server.OnlineName.Length != 0)
                return;
            string current = process.Settings.Current.EffectivePlayerName;
            if (current != Environment.UserName.Trim() || File.Exists(NamePickedFile))
            {
                nameSettled = true;
                return;
            }

            var paper = new C3ConfirmDialog("@ui.player_name.ask_title", "@ui.player_name.ask_message", "@ui.player_name.ask_confirm",
                "@ui.player_name.ask_later") { name = "ask-player-name", PrimaryControl = "ask-player-name-input" };
            string system = current.Replace(' ', '_');
            var input = new C3Input
            {
                name = "ask-player-name-input",
                value = C3OnlinePresence.ValidNickname.IsMatch(system) ? system : string.Empty
            };
            input.Q<TextField>().maxLength = 16;
            input.style.width = 240;
            VisualElement buttons = paper.Q("buttons");
            buttons.parent.Insert(buttons.parent.IndexOf(buttons), input);
            void Check() => paper.ConfirmButton.SetEnabled(C3OnlinePresence.ValidNickname.IsMatch(input.value.Trim()));
            input.RegisterValueChangedCallback(_ => Check());
            input.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is not (KeyCode.Return or KeyCode.KeypadEnter) || !paper.ConfirmButton.enabledSelf) return;
                evt.StopPropagation();
                Confirm();
            }, TrickleDown.TrickleDown);
            Check();
            void Close()
            {
                paper.RemoveFromHierarchy();
                if (namePaper == paper) namePaper = null;
            }
            void Confirm()
            {
                nameSettled = true;
                C3SettingsValues values = process.Settings.Current;
                values.PlayerName = input.value.Trim();
                Close();
                try
                {
                    process.Settings.Save(values);
                    Directory.CreateDirectory(process.UserData.Root);
                    File.WriteAllText(NamePickedFile, string.Empty);
                }
                catch (Exception exception) { Debug.LogException(exception); }
            }
            paper.Confirmed += Confirm;
            paper.Cancelled += () =>
            {
                nameSettled = true;
                Close();
            };
            namePaper = paper;
            paper.Open(controls);
            paper.schedule.Execute(() => input.FocusInput()).ExecuteLater(1);
        }
    }
}
