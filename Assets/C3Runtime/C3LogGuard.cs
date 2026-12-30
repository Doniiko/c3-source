// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UnityEngine;
using Object = UnityEngine.Object;

namespace C3Runtime
{
    // Stands before Unity's log. A warning or an error written many times a
    // frame, each with its call stack, once slowed a match for everybody and
    // filled a disk: the same text goes through a few times in a while, then
    // is only counted. Texts come from any thread, the interface's text jobs
    // among them.
    internal sealed class C3LogGuard : ILogHandler
    {
        // The interface keeps a text it already let go (C3OrphanTexts).
        private const string OrphanText = "Trying to access the DPI setting of a visual element";
        internal const int Repeats = 10;
        internal const double WindowSeconds = 30;
        // A session's warnings and errors, whatever they say: past these the
        // log only says that there are more.
        internal const int SessionLines = 20_000;
        private const int TextsKept = 256;

        private sealed class Repeated
        {
            public double Since;
            public int Written, Dropped;
        }

        private readonly ILogHandler inner;
        private readonly Func<double> clock;
        private readonly object gate = new();
        private readonly Dictionary<string, Repeated> texts = new(StringComparer.Ordinal);
        private int lines;

        [C3ProcessShared("raised by Unity's own warning on any thread, lowered by the interface")]
        private static int orphanTexts;

        internal C3LogGuard(ILogHandler inner, Func<double> clock)
        {
            this.inner = inner;
            this.clock = clock;
        }

        // Once a process, before anything else logs.
        [C3ProcessShared("Unity's log handler, one per process")]
        internal static void Install()
        {
            ILogHandler unity = UnityEngine.Debug.unityLogger.logHandler;
            // Without its plain lines the log would grow by what this saves.
            if (unity is C3LogGuard || !C3PlainLog.Keep(unity)) return;
            UnityEngine.Debug.unityLogger.logHandler = new C3LogGuard(unity,
                static () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        }

        // True once after Unity warned of a text without a panel.
        internal static bool TakeOrphanTexts() =>
            Volatile.Read(ref orphanTexts) != 0 && Interlocked.Exchange(ref orphanTexts, 0) != 0;

        public void LogFormat(LogType logType, Object context, string format, params object[] args)
        {
            if (logType == LogType.Log)
            {
                inner.LogFormat(logType, context, format, args);
                return;
            }
            // Unity's own Debug.LogWarning passes "{0}" and the text.
            string text = args is { Length: > 0 } && format == "{0}" ? args[0]?.ToString() ?? string.Empty
                : args is { Length: > 0 } ? string.Format(format, args) : format;
            if (logType == LogType.Warning && text.StartsWith(OrphanText, StringComparison.Ordinal)) Volatile.Write(ref orphanTexts, 1);
            if (!Admit(text, out string? note)) return;
            inner.LogFormat(logType, context, "{0}", text);
            if (note != null) C3PlainLog.Write("{0}", note);
        }

        public void LogException(Exception exception, Object context)
        {
            if (!Admit(exception.ToString(), out string? note)) return;
            inner.LogException(exception, context);
            if (note != null) C3PlainLog.Write("{0}", note);
        }

        // Whether the text is written now, and a line on the ones left out.
        internal bool Admit(string text, out string? note)
        {
            note = null;
            double now = clock();
            lock (gate)
            {
                if (lines >= SessionLines) return false;
                if (!texts.TryGetValue(text, out Repeated? repeated))
                {
                    if (texts.Count >= TextsKept) texts.Clear();
                    texts.Add(text, repeated = new Repeated { Since = now });
                }
                else if (now - repeated.Since >= WindowSeconds)
                {
                    if (repeated.Dropped != 0) note = $"C3 log: the text above came {repeated.Dropped} more times and was left out.";
                    repeated.Since = now;
                    repeated.Written = repeated.Dropped = 0;
                }
                if (repeated.Written >= Repeats)
                {
                    repeated.Dropped++;
                    return false;
                }
                if (++repeated.Written == Repeats)
                    note = $"C3 log: the text above repeats; for the next {WindowSeconds:F0} seconds it is only counted.";
                if (++lines == SessionLines) note = $"C3 log: {SessionLines} warnings and errors; the rest of this session's are left out.";
                return true;
            }
        }
    }
}
