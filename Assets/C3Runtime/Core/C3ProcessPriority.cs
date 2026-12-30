// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace C3Runtime
{
    // A frame or a server tick waits for a processor behind whatever else the
    // computer is busy with, as a build in the background: the game and its
    // child server go one step ahead of programs at the usual priority. Asked
    // of Windows itself: IL2CPP leaves much of System.Diagnostics.Process out.
    internal static class C3ProcessPriority
    {
        private const uint Normal = 0x20;
        private const uint AboveNormal = 0x8000;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern uint GetPriorityClass(IntPtr process);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

        public static void Raise()
        {
            if (Application.platform != RuntimePlatform.WindowsPlayer &&
                Application.platform != RuntimePlatform.WindowsServer)
                return;
            IntPtr self = GetCurrentProcess();
            // A priority someone chose stays.
            if (GetPriorityClass(self) == Normal && !SetPriorityClass(self, AboveNormal))
                Debug.Log("C3 keeps the usual process priority.");
        }
    }
}
