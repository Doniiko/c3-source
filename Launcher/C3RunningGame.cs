// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace C3Launcher
{
    // Whether a player or a match server of a folder runs, by the paths of
    // the processes. Windows names the path of any process, also another
    // user's, but not of one that is just ending: that one is asked for again
    // until it is gone. One that never tells counts as running here.
    internal static partial class C3RunningGame
    {
        private const int Tries = 30, Pause = 100;

        internal static bool Runs(string process, string root)
        {
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            for (int tries = 1;; tries++)
            {
                bool silent = false;
                foreach (Process game in Process.GetProcessesByName(process))
                    using (game)
                    {
                        if (PathOf(game.Id) is not { } file) silent = true;
                        else if (file.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                if (!silent) return false;
                if (tries == Tries) return true;
                Thread.Sleep(Pause);
            }
        }

        private static unsafe string? PathOf(int id)
        {
            const uint limited = 0x1000;
            IntPtr process = OpenProcess(limited, 0, id);
            if (process == IntPtr.Zero) return null;
            try
            {
                char[] path = new char[32_768];
                int length = path.Length;
                fixed (char* text = path)
                    return QueryFullProcessImageName(process, 0, text, ref length) != 0 ? new string(path, 0, length) : null;
            }
            finally
            {
                CloseHandle(process);
            }
        }

        [LibraryImport("kernel32.dll")]
        private static partial IntPtr OpenProcess(uint access, int inherit, int id);

        [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW")]
        private static unsafe partial int QueryFullProcessImageName(IntPtr process, uint flags, char* path, ref int length);

        [LibraryImport("kernel32.dll")]
        private static partial int CloseHandle(IntPtr handle);
    }
}
