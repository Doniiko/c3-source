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
    // What the treaty window and the strip over the match read and do.
    public sealed class C3TreatyModel
    {
        public C3TreatyState State = new();
        // The player's own country, and the others' names.
        public uint Own;
        public Func<uint, string> Name = slot => slot.ToString(CultureInfo.InvariantCulture);
        public Func<C3ResourceKind, int> Stock = _ => 0;
        // The human players an offer may go to now.
        public IReadOnlyList<uint> Partners => Enumerable.Range(1, 64).Select(slot => (uint)slot)
            .Where(slot => (State.Partners & C3Treaties.Bit(slot)) != 0).ToList();
        public Action<C3TreatyCommand> Send = _ => { };
        // Asks before it breaks the word.
        public Action<C3TreatyView> Betray = _ => { };
        public Action Open = () => { };
        // The last thing told since the window opened: it covers the
        // match's own messages.
        public string News = string.Empty;
    }

    // The treaties the player's side has or is offered, a card each. The
    // countdowns run in place: a card is built anew only as its treaty
    // changes, so a press on its buttons is never lost.
    public sealed class C3TreatyCards : C3Flex
    {
        private static readonly NumberFormatInfo Grouped = new() { NumberGroupSeparator = " ", NumberGroupSizes = new[] { 3 } };
        private readonly C3TreatyModel model;
        private readonly C3UiText text;
        private readonly bool compact;
        private readonly List<(Label Label, uint Treaty, Func<C3TreatyView, string> Text)> counting = new();
        private string built = string.Empty;

        public C3TreatyCards(C3TreatyModel model, C3UiText text, bool compact)
        {
            this.model = model;
            this.text = text;
            this.compact = compact;
            Gap = C3Space.Inset;
        }

        public static string Time(int seconds) => FormattableString.Invariant($"{seconds / 60}:{seconds % 60:00}");

        public static string Format(int value) => value.ToString("#,0", Grouped);

        public static string Names(C3TreatyModel model, ulong slots, ulong humans)
        {
            ulong shown = (slots & humans) != 0 ? slots & humans : slots;
            return string.Join(", ", Enumerable.Range(1, 64).Where(slot => (shown & C3Treaties.Bit((uint)slot)) != 0)
                .Select(slot => model.Name((uint)slot)));
        }

        // Several players' stakes together, as "food 1 200, wood 300"; a
        // resource and its number stay on one line.
        public static string Total(C3UiText text, IEnumerable<C3TreatyStake> stakes)
        {
            var sums = new long[C3Treaties.Resources];
            foreach (C3TreatyStake stake in stakes)
                for (int kind = 0; kind < sums.Length; kind++) sums[kind] += stake.Amounts[kind];
            string joined = string.Join(", ", C3ResourceTransferDialog.ResourceOrder.Where(kind => sums[(int)kind] > 0)
                .Select(kind => (UnitControlTooltips.ResourceLabel(text, kind).ToLower(text.Culture) + " " +
                    Format((int)Math.Min(int.MaxValue, sums[(int)kind]))).Replace(' ', '\u00a0')));
            return joined.Length > 0 ? joined : "0";
        }

        public void Refresh()
        {
            string next = string.Join("|", model.State.Treaties.Select(treaty =>
                FormattableString.Invariant($"{treaty.Id}:{treaty.Phase}:{treaty.Needed}:{treaty.Agreed}")));
            if (next != built)
            {
                built = next;
                Clear();
                counting.Clear();
                foreach (C3TreatyView treaty in model.State.Treaties) Add(Card(treaty));
                ApplyGap();
            }
            foreach ((Label label, uint id, Func<C3TreatyView, string> says) in counting)
                if (model.State.Treaties.Find(each => each.Id == id) is { } treaty) label.text = says(treaty);
        }

        private string Pot(C3TreatyView treaty, bool own)
        {
            ulong side = own ? treaty.SideOf(C3Treaties.Bit(model.Own)) : treaty.OtherSide(C3Treaties.Bit(model.Own));
            return (own ? text.Key("ui.treaty.pot.own", "Your side has saved up") : text.Key("ui.treaty.pot.other", "The other side has saved up")) +
                ": " + Total(text, treaty.Pots.Where(pot => (side & C3Treaties.Bit(pot.Slot)) != 0));
        }

        private string Heading(C3TreatyView treaty)
        {
            ulong own = C3Treaties.Bit(model.Own);
            string others = Names(model, treaty.OtherSide(own), treaty.Needed);
            string line = treaty.Phase switch
            {
                C3TreatyPhase.Active => text.Key("ui.treaty.card.peace", "Peace with %names%: %time% left"),
                C3TreatyPhase.Ending => text.Key("ui.treaty.card.ending", "Peace with %names% is over in %time%"),
                _ when treaty.From == model.Own => text.Key("ui.treaty.card.own", "Your offer of peace to %other%, %minutes% min · %time%"),
                _ => text.Key("ui.treaty.card.offer", "%name% offers %other% peace for %minutes% min · %time%")
            };
            return line.Replace("%minutes%", treaty.Minutes.ToString(CultureInfo.InvariantCulture))
                .Replace("%time%", Time(treaty.SecondsLeft)).Replace("%names%", others)
                .Replace("%name%", model.Name(treaty.From)).Replace("%other%", model.Name(treaty.To));
        }

        internal static Label Line(string value, string color = C3TextColors.Bright, float size = 17)
        {
            var label = new Label(value) { enableRichText = false, pickingMode = PickingMode.Ignore };
            label.style.fontSize = size;
            label.style.whiteSpace = WhiteSpace.Normal;
            label.style.marginTop = label.style.marginBottom = label.style.marginLeft = label.style.marginRight = 0;
            if (ColorUtility.TryParseHtmlString(color, out Color parsed)) label.style.color = parsed;
            return label;
        }

        private VisualElement Card(C3TreatyView treaty)
        {
            ulong own = C3Treaties.Bit(model.Own);
            var card = new C3Flex { name = "treaty-" + treaty.Id, Gap = C3Space.Tight };
            Label heading = Line(string.Empty, C3TextColors.Value, 19);
            heading.name = "heading";
            counting.Add((heading, treaty.Id, Heading));
            card.Add(heading);
            bool offer = treaty.Phase == C3TreatyPhase.Offer;
            // The strip takes one line while there is nothing to answer.
            bool oneLine = compact && !(offer && (treaty.Agreed & own) == 0);
            if (oneLine)
            {
                card.Direction = C3FlexDirection.Row;
                card.Align = C3FlexAlign.Center;
                heading.style.flexGrow = heading.style.flexShrink = 1;
            }
            if (!compact || offer && (treaty.Agreed & own) == 0)
            {
                foreach (C3TreatyStake stake in treaty.Stakes.OrderByDescending(stake => stake.Slot == model.Own))
                {
                    string whose = stake.Slot == model.Own
                        ? text.Key("ui.treaty.your_stake", "Your stake")
                        : text.Key("ui.treaty.stake_of", "Stake of %name%").Replace("%name%", model.Name(stake.Slot));
                    card.Add(Line(whose + ": " + Total(text, new[] { stake })));
                }
                foreach (bool side in treaty.InForce ? new[] { true, false } : Array.Empty<bool>())
                {
                    Label pot = Line(string.Empty);
                    pot.name = side ? "pot-own" : "pot-other";
                    counting.Add((pot, treaty.Id, each => Pot(each, side)));
                    card.Add(pot);
                }
                if (treaty.Payer != C3TributeSide.None)
                {
                    uint payer = treaty.Payer == C3TributeSide.Offerer ? treaty.From : treaty.To;
                    card.Add(Line(text.WithResource(text.Key("ui.treaty.card.tribute", "%name% pays a tribute: %amount% %resource%"),
                            UnitControlTooltips.ResourceLabel(text, treaty.Resource))
                        .Replace("%amount%", Format(treaty.Amount)).Replace("%name%", model.Name(payer))));
                }
                ulong waiting = treaty.Needed & ~treaty.Agreed & ~own;
                if (offer && waiting != 0 && !compact)
                    card.Add(Line(text.Key("ui.treaty.card.wait", "Waiting for: %names%").Replace("%names%", Names(model, waiting, waiting))));
            }

            var buttons = new C3Flex { name = "buttons", Direction = C3FlexDirection.Row, Gap = C3Space.Inset, Justify = C3FlexJustify.End };
            C3Button Button(string name, string key, string fallback, Action action)
            {
                var button = new C3Button { name = name, Size = C3ButtonSize.Small };
                button.SetCaptionKey(key, fallback);
                button.clicked += action;
                buttons.Add(button);
                return button;
            }
            void Say(C3TreatyActionKind kind) => model.Send(C3TreatyCommand.Answer(kind, treaty.Id));
            if (offer && treaty.From == model.Own)
                Button("treaty-withdraw", "ui.treaty.withdraw", "Withdraw", () => Say(C3TreatyActionKind.Withdraw));
            else if (offer)
            {
                Button("treaty-refuse", "ui.treaty.refuse", "Refuse", () => Say(C3TreatyActionKind.Refuse));
                if ((treaty.Agreed & own) == 0)
                    Button("treaty-accept", "ui.treaty.accept", "Agree", () => Say(C3TreatyActionKind.Accept));
            }
            else if (compact) Button("treaty-open", "ui.treaty.open", "Treaty", () => model.Open());
            else
            {
                Button("treaty-betray", "ui.treaty.betray", "Betray", () => model.Betray(treaty));
                if (treaty.Phase == C3TreatyPhase.Active)
                    Button("treaty-end", "ui.treaty.end", "End peace", () => Say(C3TreatyActionKind.End));
            }
            card.Add(buttons);
            return card;
        }
    }

    // The strip at the top of the match: an offer to answer, and how long a
    // truce still holds. Hidden while there is no treaty.
    public sealed class C3TreatyStrip : VisualElement
    {
        private const float Width = 460, Top = 44;
        private readonly C3Runtime.C3Process process;
        private readonly C3TreatyCards cards;
        private readonly VisualElement box;

        public C3TreatyStrip(C3Runtime.C3Process process, C3UiText text, C3TreatyModel model)
        {
            this.process = process;
            name = "treaty-strip";
            pickingMode = PickingMode.Ignore;
            style.position = Position.Absolute;
            style.left = style.right = style.top = style.bottom = 0;
            box = new VisualElement { name = "box" };
            box.style.position = Position.Absolute;
            box.style.width = Width;
            box.style.paddingTop = box.style.paddingBottom = 8;
            box.style.paddingLeft = box.style.paddingRight = 12;
            box.style.backgroundColor = new Color(0.07f, 0.05f, 0.03f, 0.86f);
            box.style.borderTopWidth = box.style.borderBottomWidth = box.style.borderLeftWidth = box.style.borderRightWidth = 1;
            box.style.borderTopColor = box.style.borderBottomColor = box.style.borderLeftColor = box.style.borderRightColor =
                new Color(0.95f, 0.87f, 0.74f, 0.35f);
            box.style.transformOrigin = new TransformOrigin(0, 0);
            cards = new C3TreatyCards(model, text, compact: true);
            box.Add(cards);
            Add(box);
            C3UiScale.KeepFitted(this, Fit);
        }

        public void Refresh(bool shown)
        {
            cards.Refresh();
            style.display = shown && cards.childCount > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void Fit()
        {
            if (!(contentRect.width > 0)) return;
            float scale = process.UiScale.Fit(contentRect.width, contentRect.height, Width, 400);
            if (!(scale > 0)) return;
            box.style.scale = new Scale(new Vector2(scale, scale));
            box.style.left = Mathf.Round((contentRect.width - Width * scale) / 2);
            box.style.top = Mathf.Round(Top * scale);
        }
    }

    // The treaty window: what holds now, and the terms of a new offer.
    public sealed class C3TreatyDialog : C3Screen
    {
        private static readonly Vector2 DesignSize = new(680, 560);
        private readonly C3Runtime.C3Process process;
        private readonly C3UiText text;
        private readonly C3TreatyModel model;
        private readonly C3TreatyCards cards;
        private readonly C3Flex form;
        private readonly C3Select partner, minutes, percent, tribute, resource;
        private readonly C3Input amount;
        private readonly VisualElement tributeRow;
        private readonly Label stake, status, none, news;
        private string partnersShown = "?";

        public C3TreatyDialog(C3Runtime.C3Process process, C3UiText text, C3TreatyModel model)
        {
            this.process = process;
            this.text = text;
            this.model = model;
            name = "treaty-dialog";
            style.position = Position.Absolute;
            style.left = style.right = style.top = style.bottom = 0;
            Window = new C3Metal { name = "window" };
            Add(Window);
            var background = new C3Skin { name = "skin" };
            background.style.flexGrow = 1;
            var header = new C3SkinHeader { name = "header" };
            header.SetTitleKey("ui.treaty.title", "Treaties");
            header.Slot.style.justifyContent = Justify.SpaceBetween;
            header.TitleLabel.style.paddingLeft = (float)C3Space.Inset;
            header.TitleLabel.style.fontSize = 17;
            var close = new C3CloseButton { name = "close" };
            close.style.marginRight = (float)C3Space.Inset;
            close.clicked += () => Closed?.Invoke();
            header.Add(close);
            Window.Add(header);
            Window.Add(new C3Rule());
            Window.Add(background);
            var scroll = new C3ScrollView { name = "body" };
            scroll.style.flexGrow = 1;
            scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            background.Add(scroll);
            var body = new C3Flex { Padding = new C3Insets(C3Space.Block), Gap = C3Space.Block };
            scroll.Add(body);
            news = C3TreatyCards.Line(string.Empty, C3TextColors.Value);
            news.name = "news";
            body.Add(news);
            cards = new C3TreatyCards(model, text, compact: false) { name = "cards" };
            body.Add(cards);

            none = Caption(this.text.Key("ui.treaty.none",
                "There is no one to offer peace to now. A side can have one treaty at a time, and no one may be left alone against two."));
            none.name = "none";
            body.Add(none);
            form = new C3Flex { name = "form", Gap = C3Space.Inset };
            partner = Select("partner", "ui.treaty.with", "Peace with", Array.Empty<(string, string)>());
            minutes = Select("minutes", "ui.treaty.minutes", "For", C3Treaties.Minutes.Select(value =>
                (Text(value), this.text.Key("ui.treaty.minutes.value", "%minutes% min").Replace("%minutes%", Text(value)))).ToArray(), 1);
            percent = Select("percent", "ui.treaty.stake", "Stake", C3Treaties.Percents.Select(value =>
                (Text(value), this.text.Key("ui.treaty.stake.value", "%percent%% of every resource").Replace("%percent%", Text(value)))).ToArray(), 1);
            stake = Caption(string.Empty);
            form.Add(stake);
            tribute = Select("tribute", "ui.treaty.tribute", "Tribute", new[]
            {
                (nameof(C3TributeSide.None), this.text.Key("ui.treaty.tribute.none", "None")),
                (nameof(C3TributeSide.Offerer), this.text.Key("ui.treaty.tribute.pay", "I pay")),
                (nameof(C3TributeSide.Asked), this.text.Key("ui.treaty.tribute.get", "They pay me"))
            });
            resource = Select("resource", "ui.transfer.resource", "Resource", C3ResourceTransferDialog.ResourceOrder.Select(kind =>
                (kind.ToString(), UnitControlTooltips.ResourceLabel(this.text, kind))).ToArray(), 5);
            tributeRow = resource.parent;
            amount = new C3Input { name = "amount", value = "1000" };
            amount.style.width = 130;
            amount.style.marginLeft = (float)C3Space.Inset;
            tributeRow.Add(amount);
            foreach (C3Select each in new[] { partner, minutes, percent, tribute, resource })
                each.RegisterValueChangedCallback(_ => Refresh());
            amount.RegisterValueChangedCallback(_ => Refresh());
            var last = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            status = Caption(string.Empty);
            status.name = "status";
            status.style.flexGrow = 1;
            status.style.flexShrink = 1;
            last.Add(status);
            Offer = new C3Button { name = "treaty-offer", Size = C3ButtonSize.Medium };
            Offer.SetCaptionKey("ui.treaty.offer", "Offer peace");
            Offer.clicked += () =>
            {
                if (Terms() is { } terms) model.Send(terms);
            };
            last.Add(Offer);
            form.Add(last);
            body.Add(form);
            Label rules = Caption(this.text.Key("ui.treaty.rules",
                "Peace holds for both teams. Each side pays a stake, and while the peace holds 10% of all it gathers is saved up in the treaty. " +
                "When the peace ends without an attack, a coin decides what everyone gets back: the stake or the savings. The rest is gone. " +
                "Whoever attacks during the peace takes a risk: the coin gives that side back all or nothing, and the traitor is marked for " +
                "10 minutes. The betrayed side takes back all it put in. Peace can also be ended honestly: war then starts in a minute. " +
                "If the offer is not accepted, the stake returns in full. " +
                "A side can have one treaty at a time, and no one may be left alone against two."));
            body.Add(rules);

            C3Layers.Register(this, () =>
            {
                Closed?.Invoke();
                return true;
            });
            C3UiScale.KeepFitted(this, FitWindow);
            schedule.Execute(Refresh).Every(250);
            Refresh();
        }

        public C3Metal Window { get; }
        public C3Button Offer { get; }
        public event Action? Closed;

        private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

        private static Label Caption(string value) => C3TreatyCards.Line(value, "#ACACAC", 16);

        private C3Select Select(string name, string key, string fallback, (string Value, string Shown)[] choices, int first = 0)
        {
            var row = new C3Flex { name = name + "-row", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center };
            Label caption = Caption(string.Empty);
            C3UiText.ApplyKey(caption, key, fallback, text);
            caption.style.width = 170;
            caption.style.flexShrink = 0;
            row.Add(caption);
            var select = new C3Select { name = name, TranslateChoices = false };
            select.style.width = 300;
            // The value comes first: the labels are looked up by it.
            select.SetValueWithoutNotify(choices.Length > 0 ? choices[first].Value : string.Empty);
            Fill(select, choices);
            row.Add(select);
            form.Add(row);
            return select;
        }

        private static void Fill(C3Select select, (string Value, string Shown)[] choices)
        {
            select.choices = choices.Select(choice => choice.Value).ToList();
            select.ChoiceLabels = choices.ToDictionary(choice => choice.Value, choice => ((string?)null, choice.Shown));
        }

        // The offer as it stands, or null while it cannot be made.
        private C3TreatyCommand? Terms()
        {
            if (!uint.TryParse(partner.value, out uint to) || !int.TryParse(minutes.value, out int time) ||
                !int.TryParse(percent.value, out int share) || !Enum.TryParse(tribute.value, out C3TributeSide payer) ||
                !Enum.TryParse(resource.value, out C3ResourceKind kind)) return null;
            int.TryParse(new string(amount.value.Where(c => c is >= '0' and <= '9').Take(9).ToArray()), out int due);
            if (payer != C3TributeSide.None && due <= 0) return null;
            if (payer == C3TributeSide.Offerer && due > model.Stock(kind) - C3Treaties.Share(model.Stock(kind), share)) return null;
            return C3TreatyCommand.Offer(new PlayerSlotId(to), time, share, payer, kind, due);
        }

        public void Refresh()
        {
            news.text = model.News;
            news.style.display = model.News.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            cards.Refresh();
            cards.style.display = cards.childCount > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            IReadOnlyList<uint> partners = model.Partners;
            string next = string.Join("|", partners.Select(slot => slot + model.Name(slot)));
            if (next != partnersShown && !partner.IsOpen)
            {
                partnersShown = next;
                string kept = partner.value;
                Fill(partner, partners.Select(slot => (slot.ToString(CultureInfo.InvariantCulture), model.Name(slot))).ToArray());
                partner.SetValueWithoutNotify(partner.choices.Contains(kept) ? kept : partner.choices.FirstOrDefault() ?? string.Empty);
            }
            bool offered = model.State.Treaties.Exists(treaty => treaty.Phase == C3TreatyPhase.Offer && treaty.From == model.Own);
            form.style.display = partners.Count > 0 && !offered ? DisplayStyle.Flex : DisplayStyle.None;
            none.style.display = partners.Count == 0 && cards.childCount == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            tributeRow.style.display = tribute.value == nameof(C3TributeSide.None) ? DisplayStyle.None : DisplayStyle.Flex;
            if (int.TryParse(percent.value, out int share))
            {
                var own = new C3TreatyStake();
                for (int kind = 0; kind < C3Treaties.Resources; kind++)
                    own.Amounts[kind] = C3Treaties.Share(model.Stock((C3ResourceKind)kind), share);
                stake.text = text.Key("ui.treaty.your_stake", "Your stake") + ": " + C3TreatyCards.Total(text, new[] { own });
            }
            bool ready = Terms() != null;
            status.text = model.State.Cooldown > 0
                ? text.Key("ui.treaty.too_soon", "A new offer is possible in %time%").Replace("%time%", C3TreatyCards.Time(model.State.Cooldown))
                : ready ? string.Empty : text.Key("ui.treaty.not_enough", "Not enough resources for the stake or the tribute");
            Offer.SetEnabled(ready && model.State.Cooldown == 0);
        }

        private void FitWindow()
        {
            if (contentRect.width > 0 && contentRect.height > 0)
                process.UiScale.FitDesign(Window, contentRect.size, DesignSize, new Rect(Vector2.zero, DesignSize));
        }
    }
}
