// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace C3Launcher
{
    // Takes out of a report what tells nothing about the game: the server's
    // password, the Windows user's name in paths and the computer's name.
    internal sealed partial class C3ReportScrub(string[] secrets)
    {
        [GeneratedRegex(@"([A-Z]:[\\/]+Users[\\/]+)[^\\/""'\r\n]+", RegexOptions.IgnoreCase)]
        private static partial Regex UserFolder { get; }

        // Unity's crash handler writes it down: UserName: 'name'.
        [GeneratedRegex(@"(UserName: ')[^']*")]
        private static partial Regex UserName { get; }

        private readonly string machine = Environment.MachineName;

        internal string Clean(string text)
        {
            foreach (string secret in secrets) text = text.Replace(secret, "[hidden]");
            if (machine.Length > 3) text = text.Replace(machine, "[computer]", StringComparison.OrdinalIgnoreCase);
            return UserName.Replace(UserFolder.Replace(text, "$1[user]"), "$1[user]");
        }
    }

    // What a session's log says, read once: the matches it played online,
    // the recordings of those it hosted, and the lines worth reading first.
    internal sealed partial class C3SessionLogReader
    {
        private const int HighlightLines = 120, HighlightLength = 420;
        private const double LongFreezeMilliseconds = 1000;
        private readonly string path;
        private readonly List<(string Name, string Path)> recordings = new();
        private readonly List<(string Title, Func<string, string?> Pick, List<string> Lines)> highlights;
        private readonly int[] totals;

        [GeneratedRegex(@"C3 online match: id=([0-9a-f]{32}) nickname=""([^""]*)""")]
        private static partial Regex OnlineMatch { get; }

        [GeneratedRegex(@"C3 recording: ""([^""]+\.c3match)""")]
        private static partial Regex Recording { get; }

        [GeneratedRegex(@"C3 hitch \[client\]: duration=([0-9.]+)ms")]
        private static partial Regex Hitch { get; }

        [GeneratedRegex(@"C3 perf (client): tick=(\d+) count=\d+ (fps=[0-9.]+) ms\([^)]*\)=(\S+) (cpu=\S+ rss=\S+).*? (ping=.*?) (server_tps=""[^""]*"")")]
        private static partial Regex Performance { get; }

        internal string? Nickname { get; private set; }
        internal bool ClosedNormally { get; private set; }
        internal DateTime LastWritten { get; }
        internal IReadOnlyList<(string Name, string Path)> Recordings => recordings;

        internal C3SessionLogReader(string path)
        {
            this.path = path;
            highlights = new()
            {
                ("Computer, graphics and online matches", line => line.Contains("C3 env:") || line.Contains("C3 graphics:") ||
                    line.Contains("C3 online match") || line.Contains("C3 perf match_start: role=client") || line.Contains("C3 perf summary [client]") ? line : null, new()),
                ("Connection and players leaving", line => Has(line, "disconnected", "connection to", "match paused", "dropped.", "timed out",
                    "shutting down", "relay via", "reconnect", "HostGone", "LostConnection") ? line : null, new()),
                // A crash writes its call stack, a line per address, after
                // the list of the loaded files.
                ("Errors", line => (Has(line, "Exception", "Error:", "[Error]", "Crash!!!", "Crashed", "failed", "ran out of memory", "Out of memory") ||
                    line.StartsWith("0x0000", StringComparison.Ordinal)) && !line.Contains("replica_errors=") && !line.Contains("SymType:") ? line : null, new()),
                ("Stood still for a second or longer", line => line.Contains("C3 stall:") ||
                    Hitch.Match(line) is { Success: true } hitch && double.Parse(hitch.Groups[1].Value, CultureInfo.InvariantCulture) >= LongFreezeMilliseconds ? line : null, new()),
                ("Bots", line => Has(line, "bot ") && Has(line, "stopped", "restart", "error", "threw", "too long", "orders dropped") ? line : null, new()),
                ("Frame rate and connection, twice a minute: tick, fps, ms (mean/p50/p90/p95/p99/max), cpu, memory, ping, match server", line =>
                    Performance.Match(line) is { Success: true } perf ? string.Join("  ", perf.Groups.Cast<Group>().Skip(2).Select(group => group.Value)) : null, new())
            };
            totals = new int[highlights.Count];
            if (!File.Exists(path)) return;
            LastWritten = File.GetLastWriteTime(path);
            // The match being played: its file, if this computer hosts it,
            // and its id, if it is online.
            string? recording = null, online = null;
            void Hosted()
            {
                if (recording == null || online == null) return;
                // A save under a new name moved the match to another file.
                recordings.RemoveAll(each => each.Name == online);
                recordings.Add((online, recording));
            }
            foreach (string line in Lines())
            {
                if (Recording.Match(line) is { Success: true } recorded)
                {
                    recording = recorded.Groups[1].Value;
                    Hosted();
                }
                // The next match records anew; a joined one records nothing.
                else if (line.StartsWith("C3 match: unloaded", StringComparison.Ordinal)) recording = online = null;
                else if (OnlineMatch.Match(line) is { Success: true } match)
                {
                    if (C3ReportJob.ValidPlayer.IsMatch(match.Groups[2].Value)) Nickname = match.Groups[2].Value;
                    online = match.Groups[1].Value + ".c3match";
                    Hosted();
                }
                else if (line.StartsWith("Input System module state changed to: Shutdown.", StringComparison.Ordinal)) ClosedNormally = true;
                for (int index = 0; index < highlights.Count; index++)
                {
                    if (highlights[index].Pick(line) is not { } picked) continue;
                    totals[index]++;
                    List<string> lines = highlights[index].Lines;
                    if (picked.Length > HighlightLength) picked = picked[..HighlightLength] + "...";
                    // A line that repeats is only counted.
                    if (lines.Count < HighlightLines && !lines.Contains(picked)) lines.Add(picked);
                }
            }
        }

        internal IEnumerable<(string Title, IReadOnlyList<string> Lines, int Total)> Highlights() =>
            highlights.Select((each, index) => (each.Title, (IReadOnlyList<string>)each.Lines, totals[index]));

        internal void CopyTo(ZipArchive package, string name, C3ReportScrub scrub)
        {
            if (!File.Exists(path)) return;
            using var to = new StreamWriter(package.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
            // A log that ran away keeps its start and its end: what led there
            // and how the session ended.
            long skipped = 0;
            using var reader = Open();
            long tail = reader.BaseStream.Length - LogEnd;
            while (reader.ReadLine() is { } line)
            {
                if (reader.BaseStream.Position is var at && at > LogStart && at < tail)
                {
                    skipped++;
                    continue;
                }
                if (skipped != 0)
                {
                    to.WriteLine($"[C3 report: {skipped} lines left out]");
                    skipped = 0;
                }
                to.WriteLine(scrub.Clean(line));
            }
        }

        private const long LogStart = 16L << 20, LogEnd = 32L << 20;

        // The match server a host leaves may still write to its own output.
        private IEnumerable<string> Lines()
        {
            using var reader = Open();
            while (reader.ReadLine() is { } line) yield return line;
        }

        private StreamReader Open() =>
            new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);

        private static bool Has(string line, params string[] words) => words.Any(word => line.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    // What Windows noted while the game ran that explains a crash or a slow
    // computer: the game's own crash, a blue screen or power loss, a restarted
    // graphics driver, a processor slowed down by heat, no memory, a failing
    // disk. Nothing about other programs.
    internal static class C3WindowsEvents
    {
        private const int Newest = 40;
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

        private static readonly (string Log, string Provider, string Ids)[] System_ =
        {
            ("System", "Microsoft-Windows-Kernel-Power", "EventID=41"),
            ("System", "EventLog", "EventID=6008"),
            ("System", "Microsoft-Windows-WER-SystemErrorReporting", "EventID=1001"),
            ("System", "Display", "EventID=4101"),
            ("System", "nvlddmkm", ""),
            ("System", "amdkmdag", ""),
            ("System", "amdwddmg", ""),
            ("System", "Microsoft-Windows-WHEA-Logger", ""),
            ("System", "Microsoft-Windows-Kernel-Processor-Power", "EventID=37"),
            ("System", "Microsoft-Windows-Resource-Exhaustion-Detector", "EventID=2004"),
            ("System", "disk", "")
        };

        internal static string Since(DateTime started, C3ReportScrub scrub)
        {
            string time = $"TimeCreated[@SystemTime>='{started.ToString("yyyy-MM-ddTHH:mm:ss.000Z", CultureInfo.InvariantCulture)}']";
            string system = string.Join(" or ", System_.Select(each =>
                $"(Provider[@Name='{each.Provider}']{(each.Ids.Length == 0 ? "" : $" and ({each.Ids})")})"));
            var text = new StringBuilder();
            text.AppendLine("== System").AppendLine(Ask("System", $"*[System[{time} and ({system})]]"));
            // The memory list names programs: only the game's own lines stay.
            text.AppendLine("== The game").AppendLine(Ask("Application",
                $"*[System[{time} and Provider[@Name='Application Error' or @Name='Application Hang']]] and *[EventData[Data='C3Game.exe']]"));
            return scrub.Clean(WithoutPrograms(text.ToString())).Replace(Environment.UserName + "\r", "[user]\r");
        }

        private static string WithoutPrograms(string text) => string.Join(Environment.NewLine, text.Split('\n').Select(line => line.TrimEnd('\r'))
            .Where(line => !line.Contains(".exe", StringComparison.OrdinalIgnoreCase) || line.Contains("C3", StringComparison.OrdinalIgnoreCase)));

        private static string Ask(string log, string query)
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.Unicode
            };
            foreach (string argument in new[] { "qe", log, "/q:" + query, "/f:text", "/rd:true", $"/c:{Newest}", "/uni:true" }) start.ArgumentList.Add(argument);
            try
            {
                using Process process = Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(Patience))
                {
                    process.Kill();
                    return "no answer";
                }
                string text = output.GetAwaiter().GetResult().TrimStart('\uFEFF').Trim();
                return process.ExitCode != 0 ? $"wevtutil: {process.ExitCode}" : text.Length == 0 ? "nothing" : text;
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                return exception.Message;
            }
        }
    }
}
