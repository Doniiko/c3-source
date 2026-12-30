// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    [UxmlElement]
    public partial class C3HudStatusStack : VisualElement
    {
        private readonly Button objectives;
        private readonly C3Image objectivesIcon;
        private readonly Button peasants;
        private readonly Button mines;
        private readonly Button producers;
        private readonly C3Image producersIcon;
        public event System.Action? ObjectivesClicked;
        public event System.Action<EventModifiers, int>? IdlePeasantsClicked;
        public event System.Action<EventModifiers, int>? IdleMinesClicked;
        public event System.Action<EventModifiers, int>? IdleProducersClicked;
        public C3HudStatusStack()
        {
            AddToClassList("c3-hud-status-stack");
            pickingMode = PickingMode.Ignore;
            C3Tooltip.Prefer(this, C3TooltipPlacement.Beside);
            // Mission objectives scroll toggle sits at the top of the left rail
            // right below the population house icon, only shown in missions.
            objectives = AddStatus("icons.control.showobjectives", "mission-objectives-toggle");
            objectives.AddToClassList("c3-hud-objectives-toggle");
            objectives.style.display = DisplayStyle.None;
            objectivesIcon = objectives.Q<C3Image>();
            peasants = AddStatus("icons.control.idlepeasants", "idle-peasants");
            mines = AddStatus("icons.control.idlemines", "idle-mines");
            // Beside the idle peasants, so the lists under the stack stay where they are.
            producers = AddStatus("icons.unit.empty", "idle-producers");
            var idle = new VisualElement { pickingMode = PickingMode.Ignore };
            idle.style.flexDirection = FlexDirection.Row;
            Insert(IndexOf(peasants), idle);
            idle.Add(peasants);
            idle.Add(producers);
            peasants.style.flexShrink = producers.style.flexShrink = 0;
            producers.style.marginLeft = 4;
            producers.style.display = DisplayStyle.None;
            Label number = producers.Q<Label>("count");
            number.style.fontSize = 18;
            number.style.color = Color.white;
            producersIcon = producers.Q<C3Image>();
            objectives.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.button == 0) ObjectivesClicked?.Invoke();
            });
            peasants.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.button == 0) IdlePeasantsClicked?.Invoke(evt.modifiers, evt.clickCount);
            });
            mines.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.button == 0) IdleMinesClicked?.Invoke(evt.modifiers, evt.clickCount);
            });
            producers.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.button == 0) IdleProducersClicked?.Invoke(evt.modifiers, evt.clickCount);
            });
        }

        public Button ObjectivesButton => objectives;
        public string ObjectivesTooltip { get; private set; } = string.Empty;

        public void SetMissionObjectivesState(bool active, bool hasObjectives, bool visible, string tooltip)
        {
            objectives.style.display = active ? DisplayStyle.Flex : DisplayStyle.None;
            if (!active)
            {
                ObjectivesTooltip = string.Empty;
                return;
            }
            bool showing = hasObjectives && visible;
            objectivesIcon.Source = showing
                ? "hud-material://icons.control.hideobjectives"
                : "hud-material://icons.control.showobjectives";
            objectives.EnableInClassList("c3-hud-objectives-empty", !hasObjectives);
            ObjectivesTooltip = tooltip ?? string.Empty;
        }

        private Button AddStatus(string source, string name)
        {
            var row = new Button { name = name };
            row.AddToClassList(C3UiSounds.SilentClickClass);
            row.AddToClassList("c3-hud-status-row");
            var image = new C3Image { Source = "hud-material://" + source };
            image.AddToClassList("c3-image");
            image.pickingMode = PickingMode.Ignore;
            row.Add(image);
            var count = new Label { name = "count", pickingMode = PickingMode.Ignore };
            count.AddToClassList("c3-hud-status-count");
            row.Add(count);
            Add(row);
            return row;
        }

        public void SetCounts(int idlePeasants, int idleMines)
        {
            peasants.Q<Label>("count").text = idlePeasants > 0 ? idlePeasants.ToString() : string.Empty;
            mines.Q<Label>("count").text = idleMines > 0 ? idleMines.ToString() : string.Empty;
            peasants.EnableInClassList("c3-hud-no-idle-workers", idlePeasants == 0);
            mines.EnableInClassList("c3-hud-no-idle-mines", idleMines == 0);
        }

        // The barracks, stables and depots that train nothing, under the icon
        // of the one a click shows next; an empty icon hides the button.
        public void SetIdleProducers(int count, string icon)
        {
            producers.style.display = icon.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            if (icon.Length == 0) return;
            if (producersIcon.Source != icon) producersIcon.Source = icon;
            producersIcon.style.opacity = count == 0 ? .4f : 1f;
            producers.Q<Label>("count").text = count > 0 ? count.ToString() : string.Empty;
        }
    }
}
