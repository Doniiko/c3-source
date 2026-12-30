// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using C3Runtime;

namespace C3Launcher
{
    // The player's own word on the session reports (C3SessionReport). The file
    // that comes with a build may only ask for them; what counts as an answer
    // is the same key in a file of the player's, where the question's answer
    // goes too. Without one nothing is sent.
    internal static partial class C3ReportConsent
    {
        internal const string Key = "sendReports";
        private const uint YesNo = 0x4, Question = 0x20, SecondButton = 0x100, Foreground = 0x10000;
        private const int Yes = 6, No = 7;

        // files: the player's, whose keys win first; shipped: the build's own.
        internal static bool Allowed(IEnumerable<string> files, string shipped, string? save, Func<bool?> ask, Action<string> notes)
        {
            // "No" counts wherever the player writes it, the build's file included.
            if (File.Exists(shipped) && JObject.Parse(File.ReadAllText(shipped))[Key] is { Type: JTokenType.Boolean } wanted && !(bool)wanted) return false;
            foreach (string file in files)
                if (!Same(file, shipped) && JObject.Parse(File.ReadAllText(file))[Key] is { Type: JTokenType.Boolean } said)
                    return (bool)said;
            if (save == null || ask() is not { } answer) return false;
            try
            {
                string? text = File.Exists(save) ? File.ReadAllText(save) : null;
                Directory.CreateDirectory(Path.GetDirectoryName(save)!);
                File.WriteAllText(save, C3ConfigFile.WithValue(text, Key, answer));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // An answer that is not kept is asked for again; until then
                // the copy that sends finds no consent either.
                notes($"C3 launcher: the answer about reports was not saved in {save}: {exception.Message}");
                return false;
            }
            return answer;
        }

        // Whether a file of the player's says yes, without asking.
        internal static bool Given(IEnumerable<string> files, string shipped) => Allowed(files, shipped, null, () => null, _ => { });

        // Null where no window could show. "No" is the button Enter presses.
        internal static bool? Ask() =>
            MessageBoxW(IntPtr.Zero, C3LauncherTexts.ReportsQuestion, C3LauncherTexts.ReportsTitle, YesNo | Question | SecondButton | Foreground) switch
            {
                Yes => true,
                No => false,
                _ => null
            };

        private static bool Same(string left, string right) =>
            string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int MessageBoxW(IntPtr owner, string text, string title, uint type);
    }
}
