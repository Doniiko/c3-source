// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI
{
    // Unity's panels keep a list of the texts on them, and shape every text
    // of it that wants a new layout. An element put back while its panel lets
    // it go stays in the list with no panel, for as long as the panel lives:
    // each layout shapes it again and warns. This takes such texts out.
    internal static class C3OrphanTexts
    {
        private const int NamesLogged = 5;
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // The panel's own list; null where this Unity has none by that name.
        internal static HashSet<TextElement>? TextsOf(IPanel panel)
        {
            for (Type? type = panel.GetType(); type != null; type = type.BaseType)
                if (type.GetField("textElementRegistry", Members | BindingFlags.DeclaredOnly) is { } field)
                    return field.GetValue(panel) is Lazy<HashSet<TextElement>> { IsValueCreated: true } texts ? texts.Value : null;
            return null;
        }

        // Out of layout only, on the main thread. Returns how many went.
        internal static int Remove()
        {
            int removed = 0;
            var seen = new HashSet<IPanel>();
            foreach (UIDocument document in Resources.FindObjectsOfTypeAll<UIDocument>())
            {
                if (document.rootVisualElement?.panel is not { } panel || !seen.Add(panel) || TextsOf(panel) is not { } texts) continue;
                var orphans = new List<TextElement>();
                foreach (TextElement text in texts)
                    if (text.panel == null) orphans.Add(text);
                foreach (TextElement orphan in orphans)
                {
                    texts.Remove(orphan);
                    if (removed++ < NamesLogged) Debug.Log($"C3 interface: a text without a panel was let go: {PathOf(orphan)}");
                }
            }
            return removed;
        }

        // Where the text is, never what it says: chat lines are the players'.
        private static string PathOf(VisualElement element)
        {
            var path = new StringBuilder();
            for (VisualElement? each = element; each != null; each = each.hierarchy.parent)
            {
                if (path.Length != 0) path.Insert(0, " > ");
                string classes = string.Join(".", each.GetClasses());
                path.Insert(0, $"{each.GetType().Name}{(string.IsNullOrEmpty(each.name) ? "" : "#" + each.name)}{(classes.Length == 0 ? "" : "." + classes)}");
            }
            return path.ToString();
        }
    }
}
