// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    /// <summary>
    /// The small parts the menu screens share: a button shown as an
    /// underlined link, for what is needed rarely, and the quiet line under a
    /// button that says what it does.
    /// </summary>
    public static class C3MenuParts
    {
        // --c3-text-caption, -value, -bright, -positive, -attention, -notice
        // and the paper's link inks (C3TextColors).
        public static Color Quiet => new(217 / 255f, 187 / 255f, 145 / 255f, .85f);
        public static Color Accent => new(1, 170 / 255f, 0);
        public static Color Bright => new(1, 220 / 255f, 170 / 255f);
        public static Color Good => new(128 / 255f, 204 / 255f, 82 / 255f);
        public static Color Busy => new(245 / 255f, 173 / 255f, 56 / 255f);
        public static Color Bad => new(235 / 255f, 151 / 255f, 112 / 255f);
        private static Color Ink => new(138 / 255f, 32 / 255f, 8 / 255f);
        private static Color InkHover => new(194 / 255f, 65 / 255f, 12 / 255f);

        // paper: on parchment, in its darker link ink.
        public static C3Button Link(C3Button button, bool paper = false, float size = 17)
        {
            Color normal = paper ? Ink : Accent, hover = paper ? InkHover : Bright;
            button.Size = C3ButtonSize.Plain;
            button.style.minHeight = 26;
            button.style.width = StyleKeyword.Auto;
            button.style.minWidth = 0;
            button.style.maxWidth = StyleKeyword.None;
            button.style.paddingLeft = button.style.paddingRight = 0;
            button.style.paddingTop = button.style.paddingBottom = 1;
            Label caption = button.Q<Label>("caption");
            caption.style.fontSize = size;
            caption.style.whiteSpace = WhiteSpace.NoWrap;
            caption.style.borderBottomWidth = 1;
            void Paint(Color color)
            {
                caption.style.color = color;
                caption.style.borderBottomColor = color;
            }
            Paint(normal);
            button.RegisterCallback<PointerEnterEvent>(_ => Paint(hover));
            button.RegisterCallback<PointerLeaveEvent>(_ => Paint(normal));
            return button;
        }

        public static Label Note(string name, float size = 15)
        {
            var note = new Label { name = name, pickingMode = PickingMode.Ignore, enableRichText = false };
            note.style.marginLeft = note.style.marginRight = note.style.marginTop = 0;
            note.style.paddingLeft = note.style.paddingRight = note.style.paddingTop = note.style.paddingBottom = 0;
            note.style.fontSize = size;
            note.style.color = Quiet;
            note.style.whiteSpace = WhiteSpace.Normal;
            note.style.unityTextAlign = TextAnchor.MiddleCenter;
            return note;
        }

        // A line of text, or nothing in its place.
        public static void Say(Label note, string? text, Color? color = null)
        {
            note.text = text ?? string.Empty;
            note.style.display = string.IsNullOrEmpty(text) ? DisplayStyle.None : DisplayStyle.Flex;
            if (color is { } shown) note.style.color = shown;
        }

        // A button and the lines that belong to it, as one item of a column.
        public static C3Flex Entry(C3Button button, params Label[] notes)
        {
            var entry = new C3Flex { name = button.name + "-entry", Gap = C3Space.Tight, Align = C3FlexAlign.Center };
            entry.Add(button);
            foreach (Label note in notes) entry.Add(note);
            return entry;
        }

        // Every button of the right column has one size.
        public static C3Button Wide(C3Button button)
        {
            button.Size = C3ButtonSize.Large;
            button.style.width = button.style.minWidth = button.style.maxWidth = 294;
            button.style.height = button.style.minHeight = button.style.maxHeight = 50;
            button.style.paddingLeft = button.style.paddingRight = 18;
            Label caption = button.Q<Label>("caption");
            caption.style.whiteSpace = WhiteSpace.NoWrap;
            caption.style.fontSize = 20;
            return button;
        }

        // The right column: its buttons start at one height on every screen and
        // the way back stands at the bottom.
        public static void Column(C3Flex place, C3Flex groups, VisualElement footer)
        {
            place.Justify = C3FlexJustify.Start;
            place.Padding = new C3Insets(C3Space.None);
            for (VisualElement step = groups; step != place; step = step.parent)
            {
                step.style.flexGrow = 1;
                step.style.flexShrink = 1;
            }
            groups.Gap = C3Space.Gap;
            var above = new VisualElement { name = "column-top", pickingMode = PickingMode.Ignore };
            above.style.flexGrow = 1;
            above.style.maxHeight = 100;
            groups.Insert(0, above);
            var below = new VisualElement { name = "column-space", pickingMode = PickingMode.Ignore };
            below.style.flexGrow = 1;
            groups.Insert(groups.IndexOf(footer), below);
        }

        // What a room is there for, at the bottom of its window in the middle:
        // status says what it waits for, over the buttons. It takes the place of
        // the screen's own bottom row, actions.
        public static void Bottom(VisualElement actions, Label status, params VisualElement[] entries)
        {
            VisualElement window = actions.parent;
            window.Q("bottom-actions")?.RemoveFromHierarchy();
            var bottom = new C3Flex { name = "bottom-actions", Gap = C3Space.Tight, Align = C3FlexAlign.Center, Justify = C3FlexJustify.End };
            bottom.style.height = BottomHeight;
            bottom.style.flexShrink = 0;
            bottom.Add(status);
            var row = new C3Flex { name = "bottom-buttons", Direction = C3FlexDirection.Row, Gap = C3Space.Section, Align = C3FlexAlign.Start };
            row.style.height = 70;
            foreach (VisualElement entry in entries) row.Add(entry);
            bottom.Add(row);
            window.Insert(window.IndexOf(actions) + 1, bottom);
            actions.style.display = DisplayStyle.None;
        }

        private const float BottomHeight = 98;
        // What the columns of a room gain or lose against their authored height.
        public const float BottomRoom = 60 - 12 - BottomHeight;

        // A line of a list one picks from; the picked one is lit.
        public static C3Button Listed(C3Button button)
        {
            button.Size = C3ButtonSize.Plain;
            button.style.height = button.style.minHeight = 50;
            button.style.width = button.style.maxWidth = StyleKeyword.Auto;
            button.style.minWidth = 0;
            button.style.alignSelf = Align.Stretch;
            button.style.justifyContent = Justify.FlexStart;
            button.style.marginLeft = button.style.marginRight = button.style.marginTop = button.style.marginBottom = 0;
            button.style.paddingLeft = 13;
            button.style.borderLeftWidth = 4;
            button.style.borderBottomWidth = 1;
            button.style.borderBottomColor = Line;
            Label caption = button.Q<Label>("caption");
            caption.style.fontSize = 19;
            caption.style.unityTextAlign = TextAnchor.MiddleLeft;
            caption.style.whiteSpace = WhiteSpace.NoWrap;
            bool over = false;
            void Paint()
            {
                button.style.backgroundColor = button.Checked ? Lit : over ? new Color(Lit.r, Lit.g, Lit.b, .18f) : Color.clear;
                button.style.borderLeftColor = button.Checked ? Edge : Color.clear;
                caption.style.color = button.Checked || over ? Bright : Quiet;
            }
            button.RegisterCallback<PointerEnterEvent>(_ => { over = true; Paint(); });
            button.RegisterCallback<PointerLeaveEvent>(_ => { over = false; Paint(); });
            button.userData = (Action)Paint;
            Paint();
            return button;
        }

        // Lights or dims a Listed or Card button.
        public static void Light(C3Button button, bool lit)
        {
            button.Checked = lit;
            (button.userData as Action)?.Invoke();
        }

        // A choice that says what it means: its name, "selected" and a line or two.
        public static C3Button Card(C3Button button, Label name, Label chosen, Label meaning)
        {
            button.Size = C3ButtonSize.Plain;
            button.Q("caption").style.display = DisplayStyle.None;
            button.style.height = StyleKeyword.Auto;
            button.style.minHeight = 102;
            button.style.width = button.style.maxWidth = StyleKeyword.Auto;
            button.style.minWidth = 0;
            button.style.flexGrow = 1;
            button.style.flexBasis = 0;
            button.style.flexDirection = FlexDirection.Column;
            button.style.alignItems = Align.Stretch;
            button.style.justifyContent = Justify.FlexStart;
            button.style.marginLeft = button.style.marginRight = button.style.marginTop = button.style.marginBottom = 0;
            button.style.paddingLeft = button.style.paddingRight = 13;
            button.style.paddingTop = button.style.paddingBottom = 9;
            var head = new VisualElement { pickingMode = PickingMode.Ignore };
            head.style.flexDirection = FlexDirection.Row;
            head.style.alignItems = Align.Center;
            name.style.fontSize = 21;
            name.style.color = Bright;
            chosen.style.fontSize = 16;
            chosen.style.color = Edge;
            chosen.style.marginLeft = 8;
            head.Add(name);
            head.Add(chosen);
            meaning.style.fontSize = 16;
            meaning.style.marginTop = 4;
            meaning.style.unityTextAlign = TextAnchor.UpperLeft;
            button.Add(head);
            button.Add(meaning);
            bool over = false;
            void Paint()
            {
                bool lit = button.Checked;
                button.style.backgroundColor = lit ? Lit : new Color(31 / 255f, 21 / 255f, 15 / 255f, over ? .4f : .69f);
                button.style.borderLeftWidth = button.style.borderRightWidth = button.style.borderTopWidth = button.style.borderBottomWidth = lit ? 2 : 1;
                Color edge = lit ? Edge : Frame;
                button.style.borderLeftColor = button.style.borderRightColor = button.style.borderTopColor = button.style.borderBottomColor = edge;
                chosen.style.display = lit ? DisplayStyle.Flex : DisplayStyle.None;
                meaning.style.color = lit ? Bright : Quiet;
            }
            button.RegisterCallback<PointerEnterEvent>(_ => { over = true; Paint(); });
            button.RegisterCallback<PointerLeaveEvent>(_ => { over = false; Paint(); });
            button.userData = (Action)Paint;
            Paint();
            return button;
        }

        private static Color Lit => new(165 / 255f, 104 / 255f, 47 / 255f, .45f);
        private static Color Edge => new(240 / 255f, 182 / 255f, 74 / 255f);
        public static Color Frame => new(107 / 255f, 75 / 255f, 47 / 255f);
        public static Color Line => new(0, 0, 0, .5f);
    }
}
