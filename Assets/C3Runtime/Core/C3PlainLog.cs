// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace C3Runtime
{
    // Lines written without the call stack that wrote them: a server's own
    // output, a script's words. Debug.LogFormat takes LogOption.NoStacktrace
    // only while Unity's own handler is the log's; behind another handler
    // every line gets a stack. This keeps the way to Unity's handler.
    internal static class C3PlainLog
    {
        [C3ProcessShared("Unity's log handler, one per process")]
        private static Action<LogType, LogOption, Object?, string, object?[]>? unity;

        // Before another handler takes the log over. Returns whether plain
        // lines stay plain behind it.
        internal static bool Keep(ILogHandler handler)
        {
            MethodInfo? method = handler.GetType().GetMethod("LogFormat",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                new[] { typeof(LogType), typeof(LogOption), typeof(Object), typeof(string), typeof(object[]) }, null);
            if (method == null) return false;
            unity = (Action<LogType, LogOption, Object?, string, object?[]>)method.CreateDelegate(
                typeof(Action<LogType, LogOption, Object?, string, object?[]>), handler);
            return true;
        }

        internal static void Write(string format, params object?[] args)
        {
            if (unity is { } write) write(LogType.Log, LogOption.NoStacktrace, null, format, args);
            else Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, format, args);
        }
    }
}
