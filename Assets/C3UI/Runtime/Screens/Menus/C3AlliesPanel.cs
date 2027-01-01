// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // What the allies' panel reads and does.
    public sealed class C3AlliesModel
    {
        public uint Own;
        public Func<uint, string> Name = slot => slot.ToString(CultureInfo.InvariantCulture);
        public Func<uint, Color> Color = _ => UnityEngine.Color.white;
        public Func<C3ResourceKind, int> Stock = _ => 0;
        public Action<uint, C3ResourceKind, int> Ask = (_, _, _) => { };
        public Action<C3AllyRequest> Give = _ => { };
        public Action<C3AllyRequest> Refuse = _ => { };
        public Action<C3AllyRequest> Withdraw = _ => { };
        // The key that opens the list, as the player has it.
        public Func<string> Key = () => string.Empty;
    }

    // The allies at the right edge of the match: a small tab under the menu
    // button, and nothing more until the player wants it. The pointer on the
    // tab shows the stocks while it stays; a click on the tab, or the key,
    // keeps them open. Only an ally's request comes up by itself. A press on
    // an ally's number asks for some of that resource. Everything but the
    // numbers is built anew only as the allies or the requests change, so a
    // press on a button is never lost, and a number that stands draws nothing.
    public sealed class C3AlliesPanel : VisualElement
    {
        // The tab and the gap under it: what stands at the edge goes lower by it.
        public const float TabHeight = 28;
        private const float ListWidth = 418, CardWidth = 310, CellWidth = 43;
        // A pointer that only passes over the tab opens nothing, and one that
        // leaves the list for a moment does not lose it.
        private const long OpenAfter = 120, CloseAfter = 350;
        internal static readonly NumberFormatInfo Grouped = new() { NumberGroupSeparator = " ", NumberGroupSizes = new[] { 3 } };
        // The resource bar's order.
        private static readonly IReadOnlyList<C3ResourceKind> Order = new[]
        {
            C3ResourceKind.Wood, C3ResourceKind.Food, C3ResourceKind.Stone,
            C3ResourceKind.Gold, C3ResourceKind.Iron, C3ResourceKind.Coal
        };
        private static readonly Color Plate = new(0.07f, 0.05f, 0.03f, 0.78f);
        private static readonly Color Quiet = new(0.07f, 0.05f, 0.03f, 0.45f);
        private static readonly Color Edge = new(0.95f, 0.87f, 0.74f, 0.3f);
        private static readonly Color Lit = new(0.95f, 0.87f, 0.74f, 0.18f);

        private readonly C3UiText text;
        private readonly C3AlliesModel model;
        private readonly VisualElement cards = new() { name = "allies-requests", pickingMode = PickingMode.Ignore };
        private readonly VisualElement own = new() { name = "allies-own-requests", pickingMode = PickingMode.Ignore };
        private readonly VisualElement tab = new() { name = "allies-toggle" };
        private readonly VisualElement list = new() { name = "allies-stocks" };
        private readonly Label title = Line(string.Empty, C3TextColors.Value, 15);
        private readonly Label key = Line(string.Empty, "#ACACAC", 13);
        private readonly C3Image arrow = new() { name = "allies-arrow", pickingMode = PickingMode.Ignore, BackgroundSize = C3BackgroundSize.Stretch };
        private readonly C3ScrollView scroll = new() { name = "allies-list" };
        private readonly Dictionary<(uint Slot, C3ResourceKind Kind), (Label Label, int Shown)> numbers = new();
        private readonly Dictionary<uint, VisualElement> forms = new();
        private readonly List<(uint Id, Label Time, Label? Have, Press? Give)> counting = new();
        private C3AllyState state = new();
        private string rowsBuilt = string.Empty, cardsBuilt = string.Empty;
        private (uint Slot, C3ResourceKind Kind)? asking;
        private bool pinned, peeking;
        private IVisualElementScheduledItem? turn;

        public C3AlliesPanel(C3UiText text, C3AlliesModel model)
        {
            this.text = text;
            this.model = model;
            name = "allies-panel";
            pickingMode = PickingMode.Ignore;
            style.alignItems = Align.FlexEnd;
            style.flexShrink = 1;
            style.minHeight = 0;
            style.display = DisplayStyle.None;

            Framed(tab);
            tab.style.flexDirection = FlexDirection.Row;
            tab.style.alignItems = Align.Center;
            tab.style.flexShrink = 0;
            tab.style.height = TabHeight - 4;
            tab.style.marginBottom = 4;
            tab.style.paddingTop = tab.style.paddingBottom = 0;
            key.style.marginLeft = 6;
            arrow.style.width = 17;
            arrow.style.height = 16;
            arrow.style.marginLeft = 6;
            tab.Add(title);
            tab.Add(key);
            tab.Add(arrow);
            tab.RegisterCallback<ClickEvent>(_ => Toggle());
            tab.RegisterCallback<PointerEnterEvent>(_ => Peek(true));
            tab.RegisterCallback<PointerLeaveEvent>(_ => Peek(false));
            Add(tab);

            cards.style.flexShrink = 0;
            cards.style.width = CardWidth;
            Add(cards);

            list.style.width = ListWidth;
            list.style.flexShrink = 1;
            list.style.minHeight = 0;
            list.RegisterCallback<PointerEnterEvent>(_ => Peek(true));
            list.RegisterCallback<PointerLeaveEvent>(_ => Peek(false));
            own.style.flexShrink = 0;
            list.Add(own);
            Framed(scroll);
            scroll.style.flexShrink = 1;
            scroll.style.minHeight = 0;
            scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            scroll.verticalScrollerVisibility = ScrollerVisibility.Auto;
            list.Add(scroll);
            Add(list);
            ShowOpen();
        }

        public bool Open => pinned || peeking;

        // The tab's click and the key: keep the list open, or put it away.
        public void Toggle()
        {
            turn?.Pause();
            pinned = !pinned;
            peeking = false;
            ShowOpen();
        }

        private void Peek(bool over)
        {
            turn?.Pause();
            if (over == peeking) return;
            turn = schedule.Execute(() =>
            {
                peeking = over;
                ShowOpen();
            }).StartingIn(over ? OpenAfter : CloseAfter);
        }

        // What stands at the screen's edge under the tab (the plan queue):
        // the cards and the list keep clear of it.
        public float EdgeTaken
        {
            set
            {
                if (cards.style.marginRight.value.value != value || cards.style.marginRight.keyword != StyleKeyword.Undefined)
                    cards.style.marginRight = list.style.marginRight = value;
            }
        }

        public void SetShown(bool shown)
        {
            DisplayStyle next = shown ? DisplayStyle.Flex : DisplayStyle.None;
            if (style.display != next) style.display = next;
        }

        public void Show(C3AllyState next)
        {
            state = next;
            string rows = (state.MayGive ? "+" : "-") + string.Join("|", state.Stocks.Select(stock => stock.Slot + (stock.Bot ? "b" : "h")));
            if (rows != rowsBuilt)
            {
                rowsBuilt = rows;
                BuildRows();
            }
            foreach (C3AllyStock stock in state.Stocks)
                foreach (C3ResourceKind kind in Order)
                {
                    (Label label, int shown) = numbers[(stock.Slot, kind)];
                    int held = stock.Amounts[(int)kind];
                    if (shown == held) continue;
                    numbers[(stock.Slot, kind)] = (label, held);
                    string value = Short(held);
                    if (label.text != value) label.text = value;
                }
            string requests = string.Join("|", state.Requests.Select(request => request.Id));
            if (requests != cardsBuilt)
            {
                cardsBuilt = requests;
                BuildCards();
            }
            Count();
        }

        // 9 999, then thousands and millions with one digit after the point.
        private string Short(int value)
        {
            if (value < 10_000) return value.ToString("#,0", Grouped);
            bool millions = value >= 1_000_000;
            double tenths = Math.Floor(value / (millions ? 100_000d : 100d)) / 10;
            return text.Key(millions ? "ui.allies.millions" : "ui.allies.thousands", millions ? "%value%M" : "%value%k")
                .Replace("%value%", tenths.ToString(tenths >= 100 ? "0" : "0.#", text.Culture));
        }

        private static Label Line(string value, string color, float size)
        {
            Label label = C3TreatyCards.Line(value, color, size);
            label.style.paddingLeft = label.style.paddingRight = label.style.paddingTop = label.style.paddingBottom = 0;
            return label;
        }

        private static void Framed(VisualElement element)
        {
            element.style.backgroundColor = Plate;
            element.style.borderTopWidth = element.style.borderBottomWidth = element.style.borderLeftWidth = element.style.borderRightWidth = 1;
            element.style.borderTopColor = element.style.borderBottomColor = element.style.borderLeftColor =
                element.style.borderRightColor = Edge;
            element.style.paddingLeft = element.style.paddingRight = 6;
            element.style.paddingTop = element.style.paddingBottom = 4;
        }

        private static C3Image Icon(C3ResourceKind kind, float size)
        {
            var icon = new C3Image
            {
                Source = "hud-material://icons.res." + ((int)kind + 1), BackgroundSize = C3BackgroundSize.Stretch,
                pickingMode = PickingMode.Ignore
            };
            icon.style.width = icon.style.height = size;
            icon.style.flexShrink = 0;
            return icon;
        }

        // A button of this panel's height: the stock ones are wider than a
        // row holds. It never takes the keyboard from the match.
        private sealed class Press : VisualElement
        {
            private static readonly Color Rest = new(0.36f, 0.2f, 0.11f, 0.95f);
            private static readonly Color Over = new(0.55f, 0.32f, 0.17f, 0.95f);
            private readonly Label label = Line(string.Empty, C3TextColors.Bright, 15);

            public Press(string id, string caption, Action pressed)
            {
                name = id;
                Framed(this);
                style.backgroundColor = Rest;
                style.borderTopColor = style.borderBottomColor = style.borderLeftColor = style.borderRightColor =
                    new Color(0.95f, 0.87f, 0.74f, 0.55f);
                style.height = 28;
                style.minWidth = 64;
                style.paddingLeft = style.paddingRight = 10;
                style.marginLeft = 6;
                style.marginTop = style.marginBottom = 2;
                style.flexShrink = 0;
                style.alignItems = Align.Center;
                style.justifyContent = Justify.Center;
                label.style.whiteSpace = WhiteSpace.NoWrap;
                label.text = caption;
                Add(label);
                RegisterCallback<PointerEnterEvent>(_ => style.backgroundColor = Over);
                RegisterCallback<PointerLeaveEvent>(_ => style.backgroundColor = Rest);
                RegisterCallback<ClickEvent>(_ =>
                {
                    if (enabledSelf) pressed();
                });
            }

            public string Caption
            {
                get => label.text;
                set
                {
                    if (label.text != value) label.text = value;
                }
            }

            public void Allow(bool allowed)
            {
                if (enabledSelf == allowed) return;
                SetEnabled(allowed);
                style.opacity = allowed ? 1f : 0.5f;
            }
        }

        private void BuildRows()
        {
            title.text = text.Key("ui.transfer.allies", "Allies");
            scroll.Clear();
            numbers.Clear();
            forms.Clear();
            asking = null;
            var heads = new VisualElement { name = "allies-heads", pickingMode = PickingMode.Ignore };
            heads.style.flexDirection = FlexDirection.Row;
            heads.style.justifyContent = Justify.FlexEnd;
            foreach (C3ResourceKind kind in Order)
            {
                var head = new VisualElement { pickingMode = PickingMode.Ignore };
                head.style.width = CellWidth;
                head.style.alignItems = Align.Center;
                head.Add(Icon(kind, 20));
                heads.Add(head);
            }
            scroll.Add(heads);
            foreach (C3AllyStock stock in state.Stocks)
            {
                uint slot = stock.Slot;
                var ally = new VisualElement { name = "ally-" + slot, pickingMode = PickingMode.Ignore };
                ally.style.borderTopWidth = 1;
                ally.style.borderTopColor = Lit;
                var line = new VisualElement { pickingMode = PickingMode.Ignore };
                line.style.flexDirection = FlexDirection.Row;
                line.style.alignItems = Align.Center;
                var mark = new VisualElement { pickingMode = PickingMode.Ignore };
                mark.style.width = mark.style.height = 11;
                mark.style.marginRight = 5;
                mark.style.flexShrink = 0;
                mark.style.backgroundColor = model.Color(slot);
                line.Add(mark);
                Label called = Line(model.Name(slot), C3TextColors.Bright, 14);
                called.style.flexGrow = called.style.flexShrink = 1;
                called.style.flexBasis = 0;
                called.style.whiteSpace = WhiteSpace.NoWrap;
                called.style.overflow = Overflow.Hidden;
                called.style.textOverflow = TextOverflow.Ellipsis;
                line.Add(called);
                foreach (C3ResourceKind kind in Order)
                {
                    var cell = new VisualElement { name = "ally-" + slot + "-" + kind };
                    cell.style.width = CellWidth;
                    cell.style.height = 24;
                    cell.style.flexShrink = 0;
                    cell.style.alignItems = Align.Center;
                    cell.style.justifyContent = Justify.Center;
                    Label number = Line(string.Empty, C3TextColors.Bright, 14);
                    number.style.whiteSpace = WhiteSpace.NoWrap;
                    cell.Add(number);
                    numbers[(slot, kind)] = (number, -1);
                    if (state.MayGive)
                    {
                        C3ResourceKind asked = kind;
                        cell.RegisterCallback<PointerEnterEvent>(_ => cell.style.backgroundColor = Lit);
                        cell.RegisterCallback<PointerLeaveEvent>(_ => cell.style.backgroundColor = StyleKeyword.Null);
                        cell.RegisterCallback<ClickEvent>(_ => AskFor(slot, asked));
                    }
                    else cell.pickingMode = PickingMode.Ignore;
                    line.Add(cell);
                }
                ally.Add(line);
                var form = new VisualElement { name = "ally-" + slot + "-ask", pickingMode = PickingMode.Ignore };
                form.style.flexDirection = FlexDirection.Row;
                form.style.alignItems = Align.Center;
                form.style.justifyContent = Justify.FlexEnd;
                form.style.display = DisplayStyle.None;
                forms[slot] = form;
                ally.Add(form);
                scroll.Add(ally);
            }
        }

        private void ShowOpen()
        {
            arrow.Source = pinned ? "hud-material://scroller.btn.up" : "hud-material://scroller.btn.down";
            tab.style.backgroundColor = Open ? Plate : Quiet;
            key.text = model.Key();
            key.style.display = key.text.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            list.style.display = Open ? DisplayStyle.Flex : DisplayStyle.None;
            if (!Open && asking is var (slot, kind)) AskFor(slot, kind);
        }

        // The amounts to ask for, under the ally; the same press closes it.
        private void AskFor(uint slot, C3ResourceKind kind)
        {
            foreach (VisualElement each in forms.Values)
            {
                each.style.display = DisplayStyle.None;
                each.Clear();
            }
            if (asking == (slot, kind))
            {
                asking = null;
                return;
            }
            asking = (slot, kind);
            VisualElement form = forms[slot];
            form.Add(Line(text.Key("ui.allies.ask", "Ask for"), C3TextColors.Value, 14));
            C3Image icon = Icon(kind, 22);
            icon.style.marginLeft = 4;
            form.Add(icon);
            void Offer(string id, string caption, int amount) => form.Add(new Press(id, caption, () =>
            {
                model.Ask(slot, kind, amount);
                AskFor(slot, kind);
            }));
            // A bot gives what it can spare, whatever the amount.
            if (state.Stocks.Find(stock => stock.Slot == slot) is { Bot: true })
                Offer("ally-ask-bot", text.Key("ui.allies.ask_bot", "Ask"), C3Allies.Amounts[0]);
            else
                foreach (int amount in C3Allies.Amounts)
                    Offer("ally-ask-" + amount.ToString(CultureInfo.InvariantCulture), amount.ToString("#,0", Grouped), amount);
            form.style.display = DisplayStyle.Flex;
            // The last row in sight opens its amounts under the list's edge.
            form.RegisterCallbackOnce<GeometryChangedEvent>(_ =>
            {
                if (form.style.display == DisplayStyle.Flex) scroll.ScrollTo(form);
            });
        }

        private void BuildCards()
        {
            cards.Clear();
            own.Clear();
            counting.Clear();
            foreach (C3AllyRequest request in state.Requests)
            {
                bool mine = request.From == model.Own;
                var card = new VisualElement { name = (mine ? "ally-own-" : "ally-request-") + request.Id };
                Framed(card);
                card.style.marginBottom = 4;
                if (!mine)
                    card.style.borderTopColor = card.style.borderBottomColor = card.style.borderLeftColor =
                        card.style.borderRightColor = new Color(1f, 0.78f, 0.3f, 0.9f);
                var top = new VisualElement { pickingMode = PickingMode.Ignore };
                top.style.flexDirection = FlexDirection.Row;
                top.style.alignItems = Align.Center;
                top.Add(Icon(request.Resource, 24));
                Label line = Line(text.WithResource(mine
                        ? text.Key("ui.allies.own_request", "You ask %name%: %amount% %resource%")
                        : text.Key("ui.allies.request", "%name% asks for %amount% %resource%"),
                    UnitControlTooltips.ResourceLabel(text, request.Resource))
                    .Replace("%amount%", request.Amount.ToString("#,0", Grouped))
                    .Replace("%name%", model.Name(mine ? request.To : request.From)), mine ? C3TextColors.Bright : C3TextColors.Value, 15);
                line.style.flexGrow = line.style.flexShrink = 1;
                line.style.marginLeft = 4;
                top.Add(line);
                Label time = Line(string.Empty, "#ACACAC", 14);
                time.style.marginLeft = 6;
                time.style.flexShrink = 0;
                top.Add(time);
                card.Add(top);
                var bottom = new VisualElement { pickingMode = PickingMode.Ignore };
                bottom.style.flexDirection = FlexDirection.Row;
                bottom.style.alignItems = Align.Center;
                bottom.style.justifyContent = Justify.FlexEnd;
                Label? have = null;
                Press? give = null;
                if (mine) bottom.Add(new Press("ally-withdraw", text.Key("btn.cancel", "Cancel"), () => model.Withdraw(request)));
                else
                {
                    have = Line(string.Empty, C3TextColors.Bright, 14);
                    have.style.flexGrow = have.style.flexShrink = 1;
                    bottom.Add(have);
                    Press? refuse = null;
                    refuse = new Press("ally-refuse", text.Key("ui.allies.refuse", "Refuse"), () =>
                    {
                        model.Refuse(request);
                        refuse!.Allow(false);
                    });
                    bottom.Add(refuse);
                    give = new Press("ally-give", string.Empty, () => model.Give(request));
                    bottom.Add(give);
                }
                card.Add(bottom);
                counting.Add((request.Id, time, have, give));
                (mine ? own : cards).Add(card);
            }
        }

        // The seconds left, and what the player holds of what it is asked.
        private void Count()
        {
            foreach ((uint id, Label time, Label? have, Press? give) in counting)
            {
                if (state.Requests.Find(each => each.Id == id) is not { } request) continue;
                time.text = C3TreatyCards.Time(request.SecondsLeft);
                if (have == null || give == null) continue;
                int held = Math.Max(0, model.Stock(request.Resource));
                have.text = text.Key("ui.transfer.stock", "You have") + ": " + held.ToString("#,0", Grouped);
                string caption = text.Key("ui.allies.give", "Give %amount%")
                    .Replace("%amount%", Math.Min(held, request.Amount).ToString("#,0", Grouped));
                give.Caption = caption;
                give.Allow(held > 0);
            }
        }
    }
}
