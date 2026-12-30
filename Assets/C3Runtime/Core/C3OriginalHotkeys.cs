// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine.InputSystem;

namespace C3Runtime
{
    // Takes over, once, the keys the player set in the original game. The
    // original keeps them under the player's documents, apart from the
    // defaults in its own folder; its file is only ever read.
    public static class C3OriginalHotkeys
    {
        // Its presence in the player's data folder says the keys were taken,
        // so a player who resets or changes them here is never overruled.
        private const string TakenFile = "original-hotkeys-taken";

        private static readonly Regex Row = new(
            @"struct\.begin(?<body>.*?)struct\.end", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        private static readonly Regex Field = new(
            @"^[ \t]*(?<name>Key|Action)[ \t]*=[ \t]*(?<value>.*?)[ \t]*\r?$",
            RegexOptions.Multiline | RegexOptions.CultureInvariant);
        private static readonly Regex Building = new(@"^build\|%\w+%(?<name>\w+)$", RegexOptions.CultureInvariant);

        // The original's names where ours differ. Its unit|cancelguard shares
        // the guard's key here.
        private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unit|attack"] = "unit:attackmove",
            ["unit|standground"] = "unit:hold",
            ["unit|nostandground"] = "unit:release",
            ["select|unitsofsametype"] = "select:sametype",
            ["select|addunitsofsametype"] = "select:addsametype",
            ["select|allunitsofsametype"] = "select:allsametype",
            ["select|addallunitsofsametype"] = "select:addallsametype"
        };

        public static string PlayerFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "cossacks", "hotkeys", "hotkeys.cfg");

        // The bindings with the player's original keys, or null when there is
        // nothing to take: they were taken before, the player never ran the
        // original, or every key is already as there.
        public static C3HotkeyBinding[]? TakeOnce(C3HotkeyBinding[] current, string gameRoot, string userData,
            string playerFile, Action<string> log)
        {
            string taken = Path.Combine(userData, TakenFile);
            try
            {
                if (File.Exists(taken) || !File.Exists(playerFile)) return null;
                string defaults = File.ReadAllText(Path.Combine(gameRoot, "data", "game", "var", "hotkeys.cfg"));
                C3HotkeyBinding[] result = Take(current, defaults, File.ReadAllText(playerFile), log, out int count);
                Directory.CreateDirectory(userData);
                File.WriteAllText(taken, string.Empty);
                log($"C3 hotkeys: {count} taken from the original game.");
                return count == 0 ? null : result;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                log($"C3 hotkeys: the original's keys were not taken ({exception.Message}).");
                return null;
            }
        }

        // A key the player set here already stays, and what it clashes with is
        // not taken. A default of ours that clashes with a taken key gives way.
        internal static C3HotkeyBinding[] Take(C3HotkeyBinding[] current, string defaults, string player,
            Action<string> log, out int count)
        {
            IReadOnlyList<C3HotkeyDefinition> definitions = Definitions(defaults);
            C3HotkeyBindings bindings = C3HotkeyBindings.Decode(current);
            var own = new HashSet<string>((current ?? Array.Empty<C3HotkeyBinding>()).Select(entry => entry.Id), StringComparer.Ordinal);
            var listed = new HashSet<string>(StringComparer.Ordinal);
            var wanted = new List<(C3HotkeyDefinition Definition, C3HotkeyChord Chord)>();
            foreach ((string key, string action) in Rows(player))
            {
                if (Id(action) is not { } id || definitions.FirstOrDefault(item => item.Id == id) is not { } definition ||
                    !listed.Add(definition.Group ?? definition.Id))
                    continue;
                listed.Add(definition.Id);
                if (!TryChord(key, out C3HotkeyChord chord))
                {
                    log($"C3 hotkeys: the original's '{key}' for {id} is no key here.");
                    continue;
                }
                if (own.Contains(id) || chord.Equals(definition.Primary)) continue;
                wanted.Add((definition, chord));
            }

            count = 0;
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach ((C3HotkeyDefinition definition, C3HotkeyChord chord) in wanted)
            {
                string? blocker = chord.Key == Key.None ? null
                    : C3Hotkeys.Reserved.FirstOrDefault(key => key.Blocks(chord))?.Title ??
                      definitions.FirstOrDefault(other => own.Contains(other.Id) && Holds(bindings, definition, other, chord))?.Id;
                if (blocker != null)
                {
                    log($"C3 hotkeys: {chord} for {definition.Id} was not taken, {blocker} has it.");
                    continue;
                }
                bindings.Set(definition, chord, definitions: definitions);
                foreach (C3HotkeyDefinition shared in C3Hotkeys.Sharing(definition, definitions)) set.Add(shared.Id);
                count++;
            }
            foreach ((C3HotkeyDefinition definition, C3HotkeyChord chord) in wanted)
            {
                if (chord.Key == Key.None || !set.Contains(definition.Id)) continue;
                foreach (C3HotkeyDefinition other in definitions)
                {
                    // What the original itself put on one key stays there.
                    if (set.Contains(other.Id) || listed.Contains(other.Id) || !Holds(bindings, definition, other, chord)) continue;
                    if (chord.Equals(bindings.Get(other))) bindings.Set(other, default, definitions: definitions);
                    if (chord.Equals(bindings.Get(other, true))) bindings.Set(other, default, true, definitions);
                    log($"C3 hotkeys: {other.Id} gave {chord} up to {definition.Id}.");
                }
            }
            return bindings.Entries();
        }

        private static bool Holds(C3HotkeyBindings bindings, C3HotkeyDefinition definition, C3HotkeyDefinition other,
            C3HotkeyChord chord) => C3Hotkeys.Conflict(definition, other) &&
            (chord.Equals(bindings.Get(other)) || chord.Equals(bindings.Get(other, true)));

        // Ours with the original's buildings, as its asset catalog lists them.
        private static IReadOnlyList<C3HotkeyDefinition> Definitions(string defaults)
        {
            var buildings = new List<C3BuildingHotkey>();
            foreach ((string key, string action) in Rows(defaults))
            {
                if (Building.Match(action) is not { Success: true } match) continue;
                string name = match.Groups["name"].Value;
                if (buildings.Any(building => building.Building == name)) continue;
                buildings.Add(new C3BuildingHotkey(name, Enum.TryParse(key, true, out Key read) ? read : Key.None,
                    name is "gol" or "iro" or "coa" ? "min" : null));
            }
            return C3Hotkeys.WithBuildings(buildings);
        }

        private static string? Id(string action)
        {
            if (Building.Match(action) is { Success: true } building) return "build:" + building.Groups["name"].Value;
            if (Names.TryGetValue(action, out string? id)) return id;
            string[] parts = action.Split('|');
            return parts.Length == 2 && parts[0] is "unit" or "squad" or "select" or "interface"
                ? parts[0] + ":" + parts[1] : null;
        }

        private static IEnumerable<(string Key, string Action)> Rows(string text)
        {
            foreach (Match row in Row.Matches(text))
            {
                string key = string.Empty, action = string.Empty;
                foreach (Match field in Field.Matches(row.Groups["body"].Value))
                    if (field.Groups["name"].Value == "Key") key = field.Groups["value"].Value;
                    else action = field.Groups["value"].Value;
                if (action.Length > 0) yield return (key, action);
            }
        }

        // "Ctrl+Shift+A"; empty is no key.
        internal static bool TryChord(string text, out C3HotkeyChord chord)
        {
            chord = default;
            string rest = text.Trim();
            if (rest.Length == 0) return true;
            bool control = false, alt = false, shift = false;
            while (true)
            {
                if (Modifier("Ctrl+")) control = true;
                else if (Modifier("Alt+")) alt = true;
                else if (Modifier("Shift+")) shift = true;
                else break;
            }
            if (!TryKey(rest, out Key key)) return false;
            chord = new C3HotkeyChord(key, control, alt, shift);
            return true;

            bool Modifier(string name)
            {
                if (rest.Length <= name.Length || !rest.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return false;
                rest = rest.Substring(name.Length).TrimStart();
                return true;
            }
        }

        private static bool TryKey(string name, out Key key)
        {
            key = Key.None;
            if (name.Length == 1)
            {
                char letter = char.ToUpperInvariant(name[0]);
                key = letter switch
                {
                    >= 'A' and <= 'Z' => Key.A + (letter - 'A'),
                    '0' => Key.Digit0,
                    >= '1' and <= '9' => Key.Digit1 + (letter - '1'),
                    '`' or '~' => Key.Backquote,
                    '-' => Key.Minus,
                    '=' => Key.Equals,
                    '[' => Key.LeftBracket,
                    ']' => Key.RightBracket,
                    '\\' => Key.Backslash,
                    ';' => Key.Semicolon,
                    '\'' => Key.Quote,
                    ',' => Key.Comma,
                    '.' => Key.Period,
                    '/' => Key.Slash,
                    _ => Key.None
                };
                return key != Key.None;
            }
            if (name.StartsWith("Num ", StringComparison.OrdinalIgnoreCase) && name.Length == 5)
            {
                key = name[4] switch
                {
                    >= '0' and <= '9' => Key.Numpad0 + (name[4] - '0'),
                    '+' => Key.NumpadPlus,
                    '-' => Key.NumpadMinus,
                    '*' => Key.NumpadMultiply,
                    '/' => Key.NumpadDivide,
                    '.' => Key.NumpadPeriod,
                    _ => Key.None
                };
                return key != Key.None;
            }
            if (name.Length is 2 or 3 && name[0] is 'F' or 'f' && int.TryParse(name.Substring(1), out int number) &&
                number is >= 1 and <= 12)
            {
                key = Key.F1 + (number - 1);
                return true;
            }
            key = name.ToUpperInvariant() switch
            {
                "SPACE" => Key.Space,
                "TAB" => Key.Tab,
                "ENTER" => Key.Enter,
                "PGUP" => Key.PageUp,
                "PGDN" => Key.PageDown,
                "HOME" => Key.Home,
                "END" => Key.End,
                "INS" => Key.Insert,
                "LEFT" => Key.LeftArrow,
                "RIGHT" => Key.RightArrow,
                "UP" => Key.UpArrow,
                "DOWN" => Key.DownArrow,
                _ => Key.None
            };
            return key != Key.None;
        }
    }
}
