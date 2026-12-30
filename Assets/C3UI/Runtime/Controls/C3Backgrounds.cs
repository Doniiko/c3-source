// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3UI.Controls
{
    // The pictures behind the menus and the loading screen
    // (builtin/interface/backgrounds), each drawn to cover its screen.
    internal static class C3Backgrounds
    {
        public const string Prefix = "hud-material://c3.background.";
        private const int Count = 5;

        public const string Menu = Prefix + "1";
        public const string Multiplayer = Prefix + "5";

        // A load shows any of them.
        public static string Random() => Prefix + UnityEngine.Random.Range(1, Count + 1);
    }
}
