// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Runtime.InteropServices;

namespace C3Launcher
{
    // The Windows shell's own progress window with its Cancel button
    // (IProgressDialog), called through its table of functions: NativeAOT has
    // no built-in COM. The shell draws it on a thread of its own. Where it
    // cannot be made, nothing shows and nothing is cancelled.
    internal sealed unsafe partial class C3ProgressWindow : IDisposable
    {
        private static readonly Guid Class = new("F8383852-FCD3-11d1-A6B9-006097DF5BD4");
        private static readonly Guid Interface = new("EBBC7C04-315E-11d2-B62F-006097DF5BD4");
        private static readonly Guid WindowInterface = new("00000114-0000-0000-C000-000000000046");
        private const uint InProcess = 1, AutoTime = 2, NoMinimize = 8;
        // The places in the table, after IUnknown's three.
        private const int ReleasePlace = 2, StartPlace = 3, StopPlace = 4, TitlePlace = 5, CancelledPlace = 7, ProgressPlace = 9, LinePlace = 10,
            CancelTextPlace = 11;
        // IOleWindow::GetWindow, in a table of its own.
        private const int WindowPlace = 3;
        private void** dialog;
        private bool inFront;

        internal C3ProgressWindow(string title, string cancelling)
        {
            void** made = null;
            if (!OperatingSystem.IsWindows() || CoCreateInstance(in Class, null, InProcess, in Interface, &made) < 0 || made == null) return;
            dialog = made;
            fixed (char* text = title) ((delegate* unmanaged[Stdcall]<void*, char*, int>)Function(TitlePlace))(dialog, text);
            fixed (char* text = cancelling) ((delegate* unmanaged[Stdcall]<void*, char*, void*, int>)Function(CancelTextPlace))(dialog, text, null);
            ((delegate* unmanaged[Stdcall]<void*, void*, void*, uint, void*, int>)Function(StartPlace))(dialog, null, null, AutoTime | NoMinimize, null);
        }

        internal bool Cancelled => dialog != null && ((delegate* unmanaged[Stdcall]<void*, int>)Function(CancelledPlace))(dialog) != 0;

        internal void Say(string line)
        {
            if (dialog == null) return;
            fixed (char* text = line) ((delegate* unmanaged[Stdcall]<void*, uint, char*, int, void*, int>)Function(LinePlace))(dialog, 1, text, 0, null);
        }

        internal void Show(long done, long whole)
        {
            if (dialog == null) return;
            ((delegate* unmanaged[Stdcall]<void*, ulong, ulong, int>)Function(ProgressPlace))(dialog, (ulong)done, (ulong)whole);
            if (!inFront) inFront = ComeForward();
        }

        // The shell opens the window behind whatever the player started the
        // game from. Whoever was just started by them may bring it forward,
        // once: later it may stay where they put it.
        private bool ComeForward()
        {
            void** window = null;
            Guid wanted = WindowInterface;
            if (((delegate* unmanaged[Stdcall]<void*, Guid*, void***, int>)Function(0))(dialog, &wanted, &window) < 0 || window == null) return true;
            IntPtr handle = IntPtr.Zero;
            ((delegate* unmanaged[Stdcall]<void*, IntPtr*, int>)((void**)*window)[WindowPlace])(window, &handle);
            ((delegate* unmanaged[Stdcall]<void*, uint>)((void**)*window)[ReleasePlace])(window);
            // It appears a moment after the dialog starts.
            if (handle == IntPtr.Zero || IsWindowVisible(handle) == 0) return false;
            SetForegroundWindow(handle);
            return true;
        }

        public void Dispose()
        {
            if (dialog == null) return;
            ((delegate* unmanaged[Stdcall]<void*, int>)Function(StopPlace))(dialog);
            ((delegate* unmanaged[Stdcall]<void*, uint>)Function(ReleasePlace))(dialog);
            dialog = null;
        }

        private void* Function(int place) => ((void**)*dialog)[place];

        [LibraryImport("user32.dll")]
        private static partial int IsWindowVisible(IntPtr window);

        [LibraryImport("user32.dll")]
        private static partial int SetForegroundWindow(IntPtr window);

        [LibraryImport("ole32.dll")]
        private static partial int CoCreateInstance(in Guid type, void* outer, uint context, in Guid wanted, void*** made);
    }
}
