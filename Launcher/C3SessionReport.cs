// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace C3Launcher
{
    // Report of a session for the coordinator that asks for one: a second
    // copy of the launcher waits beside the player, notes how busy the
    // computer is, and once the player is gone packs the session's log, what
    // crashed and what Windows says about it, and sends the package with the
    // recordings of the online matches this computer hosted (C3ReportSender).
    // It never sends while a game runs, and what it could not send goes after
    // a later session. Windows only: elsewhere the launcher becomes the player.
    //
    // Only where a config file sets "sendReports" (the builds players get
    // from the owner of a coordinator do) and the player agreed (C3ReportConsent).
    internal static partial class C3SessionReport
    {
        internal const string Word = "--session-report";
        private const string PlayerProcess = "C3Game";
        private const int SampleMilliseconds = 10_000;
        private const long MaximumCrashFile = 40L << 20;
        private static readonly TimeSpan JobAge = TimeSpan.FromDays(30);

        // Starts the copy that waits; it needs no window and holds no folder
        // the player may want to move.
        internal static void Watch(int player, string log, string? config)
        {
            try
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath()
                };
                start.ArgumentList.Add(Word);
                start.ArgumentList.Add(player.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add(log);
                if (config != null) start.ArgumentList.Add(config);
                using Process? process = Process.Start(start);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                Console.Error.WriteLine($"C3 launcher: no session report: {exception.Message}");
            }
        }

        internal static int Run(string[] args, C3ReportServer? server)
        {
            if (server == null || args.Length < 3 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int player)) return 2;
            string log = Path.GetFullPath(args[2]);
            string folder = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(log))!, "Reports");
            var notes = new C3ReportNotes(Path.Combine(folder, "reports.log"), server.Secrets);
            try
            {
                Directory.CreateDirectory(folder);
                using (var self = Process.GetCurrentProcess()) self.PriorityClass = ProcessPriorityClass.BelowNormal;
                RunAsync(folder, player, log, server, notes).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception exception)
            {
                // Nothing here may bother the player.
                notes.Add($"stopped: {exception}");
                return 1;
            }
        }

        private static async Task RunAsync(string folder, int player, string log, C3ReportServer server, C3ReportNotes notes)
        {
            using IDisposable? game = PlayerHandle.Open(player, out PlayerHandle? handle);
            using C3ReportJob job = C3ReportJob.Create(folder, log, BootTime());
            using var sender = new C3ReportSender(server, notes);
            // Sessions the computer went down in, or whose report found no
            // network: their small packages go now, the recordings later.
            Task earlier = Task.Run(() => SendWaiting(folder, sender, notes, recordings: false));
            int? exit = await SampleAsync(job, handle);
            try { await earlier; }
            catch (Exception exception) { notes.Add($"earlier reports: {exception.Message}"); }
            if (exit is not 0) await CrashWrittenAsync();
            Pack(job, folder, exit, notes);
            await sender.SendAsync(job, recordings: false);
            if (!await GameGoneAsync()) return;
            await sender.SendAsync(job, recordings: true);
            await SendWaiting(folder, sender, notes, recordings: true);
        }

        // The jobs earlier sessions left. One another launcher works on is
        // locked, and skipped.
        private static async Task SendWaiting(string folder, C3ReportSender sender, C3ReportNotes notes, bool recordings)
        {
            foreach (string file in Directory.GetFiles(folder, "*" + C3ReportJob.Extension).OrderDescending(StringComparer.Ordinal))
            {
                using C3ReportJob? job = C3ReportJob.Open(file);
                if (job == null) continue;
                if (DateTime.UtcNow - job.Started > JobAge)
                {
                    job.Delete();
                    continue;
                }
                if (!job.Packed) Pack(job, folder, null, notes);
                if (!await sender.SendAsync(job, recordings)) return;
            }
        }

        // Notes the load until the player exits: the whole computer's, the
        // game's own part of it, and the memory left. Other programs are only
        // a number here, never names. Returns the exit code.
        private static async Task<int?> SampleAsync(C3ReportJob job, PlayerHandle? player)
        {
            if (player == null) return null;
            using var table = new StreamWriter(new FileStream(job.LoadPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                new UTF8Encoding(false)) { AutoFlush = true };
            table.WriteLine("time,cpu_percent,c3_cpu_percent,free_memory_mb,free_commit_mb,c3_memory_mb");
            CpuTimes before = CpuTimes.Read();
            double gameBefore = Game().Seconds;
            var clock = Stopwatch.StartNew();
            while (!await Task.Run(() => player.Wait(SampleMilliseconds)))
            {
                CpuTimes now = CpuTimes.Read();
                (double game, long gameMemory) = Game();
                double seconds = clock.Elapsed.TotalSeconds;
                clock.Restart();
                double busy = now.BusyPercentSince(before);
                double own = Math.Max(0, game - gameBefore) / seconds / Environment.ProcessorCount * 100;
                (before, gameBefore) = (now, game);
                (long memory, long commit) = Memory();
                table.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{DateTime.Now:HH:mm:ss},{busy:F0},{own:F0},{memory >> 20},{commit >> 20},{gameMemory >> 20}"));
            }
            return player.ExitCode();
        }

        // The processor time and the memory of the game and its match servers.
        private static (double Seconds, long Memory) Game()
        {
            double seconds = 0;
            long memory = 0;
            foreach (Process each in Process.GetProcessesByName(PlayerProcess))
                using (each)
                    try
                    {
                        seconds += each.TotalProcessorTime.TotalSeconds;
                        memory += each.PrivateMemorySize64;
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return (seconds, memory);
        }

        // Unity's crash handler writes its folder after the player is gone.
        private static async Task CrashWrittenAsync()
        {
            for (int second = 0; second < 30; second++)
            {
                await Task.Delay(1000);
                if (second < 3) continue;
                Process[] handlers = Process.GetProcessesByName("UnityCrashHandler64");
                foreach (Process handler in handlers) handler.Dispose();
                if (handlers.Length == 0) return;
            }
        }

        // The match server a host leaves plays on for the others and closes
        // the recording at its end; a new game has the network to itself.
        private static async Task<bool> GameGoneAsync()
        {
            for (int minute = 0; minute < 4 * 60; minute += 5)
            {
                if (!GameRuns()) return true;
                await Task.Delay(5000);
            }
            return !GameRuns();
        }

        internal static bool GameRuns()
        {
            Process[] games = Process.GetProcessesByName(PlayerProcess);
            foreach (Process game in games) game.Dispose();
            return games.Length != 0;
        }

        private static void Pack(C3ReportJob job, string folder, int? exit, C3ReportNotes notes)
        {
            var log = new C3SessionLogReader(job.Log);
            string part = job.PackagePath + ".part";
            bool restarted = BootTime() > job.Boot + 60;
            var scrub = new C3ReportScrub(notes.Secrets);
            string[] crashes = CrashFolders(job.Started);
            using (var package = new ZipArchive(new FileStream(part, FileMode.Create, FileAccess.ReadWrite), ZipArchiveMode.Create))
            {
                log.CopyTo(package, "game.log", scrub);
                foreach (string crash in crashes)
                    foreach (string file in Directory.GetFiles(crash))
                    {
                        // Unity's copy of the same log.
                        if (Path.GetExtension(file) == ".log" && !Path.GetFileName(file).Equals("error.log", StringComparison.OrdinalIgnoreCase)) continue;
                        if (new FileInfo(file).Length <= MaximumCrashFile) Add(package, file, $"crash/{Path.GetFileName(crash)}/{Path.GetFileName(file)}", notes);
                    }
                if (File.Exists(job.LoadPath)) Add(package, job.LoadPath, "load.csv", notes);
                Write(package, "windows.txt", C3WindowsEvents.Since(job.Started, scrub));
                Write(package, "summary.txt", Summary(job, log, exit, restarted, crashes.Length));
            }
            File.Move(part, job.PackagePath, overwrite: true);
            string names = Path.Combine(folder, "player.txt");
            job.Pack(log.Nickname ?? Remembered(names), log.Recordings);
            if (log.Nickname != null) File.WriteAllText(names, log.Nickname);
            TryDelete(job.LoadPath);
        }

        // The last online nickname, else a random name that stays this computer's.
        private static string Remembered(string file)
        {
            try
            {
                if (File.Exists(file) && File.ReadAllText(file).Trim() is var name && C3ReportJob.ValidPlayer.IsMatch(name)) return name;
            }
            catch (IOException) { }
            string fresh = "PC-" + Guid.NewGuid().ToString("N")[..6];
            File.WriteAllText(file, fresh);
            return fresh;
        }

        private static string Summary(C3ReportJob job, C3SessionLogReader log, int? exit, bool restarted, int crashes)
        {
            string how = restarted && exit == null ? "THE COMPUTER RESTARTED OR LOST POWER during the game"
                : exit == null ? "unknown: the launcher was stopped before the game ended"
                : exit == 0 && crashes == 0 ? "closed normally"
                : crashes != 0 ? "THE GAME CRASHED (see crash/)"
                : log.ClosedNormally ? exit < 0 ? "THE GAME CRASHED WHILE IT WAS CLOSING" : "closed normally, with an exit code"
                : "THE GAME ENDED SUDDENLY: a crash, or somebody ended it in Task Manager";
            var text = new StringBuilder();
            text.AppendLine(CultureInfo.InvariantCulture, $"Session: {job.Session}");
            text.AppendLine(CultureInfo.InvariantCulture, $"Started: {job.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss} (local), {job.Started:yyyy-MM-dd HH:mm:ss} UTC");
            text.AppendLine(CultureInfo.InvariantCulture, $"Log last written: {log.LastWritten:yyyy-MM-dd HH:mm:ss} (local)");
            text.AppendLine(CultureInfo.InvariantCulture, $"How it ended: {how}");
            text.AppendLine(CultureInfo.InvariantCulture, $"Exit code: {(exit is { } code ? $"{code} (0x{unchecked((uint)code):X8})" : "none")}");
            text.AppendLine(CultureInfo.InvariantCulture, $"Computer started: {DateTimeOffset.FromUnixTimeSeconds(BootTime()).ToLocalTime():yyyy-MM-dd HH:mm:ss} (local)");
            text.AppendLine();
            foreach ((string title, IReadOnlyList<string> lines, int total) in log.Highlights())
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"== {title}: {total}");
                foreach (string line in lines) text.AppendLine(line);
                text.AppendLine();
            }
            return new C3ReportScrub(Array.Empty<string>()).Clean(text.ToString());
        }

        private static string[] CrashFolders(DateTime started)
        {
            string crashes = Path.Combine(Path.GetTempPath(), "C3", "C3", "Crashes");
            return Directory.Exists(crashes)
                ? Directory.GetDirectories(crashes).Where(each => Directory.GetLastWriteTimeUtc(each) >= started).Take(5).ToArray()
                : Array.Empty<string>();
        }

        private static void Add(ZipArchive package, string file, string name, C3ReportNotes notes)
        {
            try
            {
                using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using Stream to = package.CreateEntry(name, CompressionLevel.Optimal).Open();
                from.CopyTo(to);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                notes.Add($"{name}: {exception.Message}");
            }
        }

        private static void Write(ZipArchive package, string name, string text)
        {
            using var to = new StreamWriter(package.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(true));
            to.Write(text);
        }

        internal static void TryDelete(string file)
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        // When the computer started, in seconds since 1970: a later one than
        // the job's means it restarted under the game.
        private static long BootTime() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Environment.TickCount64 / 1000;

        private static (long Memory, long Commit) Memory()
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? ((long)status.AvailablePhysical, (long)status.AvailableCommit) : (0, 0);
        }

        private readonly record struct CpuTimes(long Idle, long All)
        {
            public static CpuTimes Read() => GetSystemTimes(out long idle, out long kernel, out long user)
                ? new CpuTimes(idle, kernel + user)
                : default;

            // Kernel time holds the idle time.
            public double BusyPercentSince(CpuTimes before) =>
                All <= before.All ? 0 : Math.Clamp(100d * (1 - (Idle - before.Idle) / (double)(All - before.All)), 0, 100);
        }

        // The player's process, held open so its exit code outlives it.
        private sealed class PlayerHandle(IntPtr handle) : IDisposable
        {
            private const uint Synchronize = 0x00100000, QueryLimited = 0x1000, Signalled = 0;

            public static IDisposable? Open(int process, out PlayerHandle? opened)
            {
                IntPtr handle = OpenProcess(Synchronize | QueryLimited, false, process);
                opened = handle == IntPtr.Zero ? null : new PlayerHandle(handle);
                return opened;
            }

            public bool Wait(int milliseconds) => WaitForSingleObject(handle, (uint)milliseconds) == Signalled;
            public int? ExitCode() => GetExitCodeProcess(handle, out uint code) ? unchecked((int)code) : null;
            public void Dispose() => CloseHandle(handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length;
            public uint Load;
            public ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit, TotalVirtual, AvailableVirtual, AvailableExtended;
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int process);

        [LibraryImport("kernel32.dll")]
        private static partial uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetExitCodeProcess(IntPtr handle, out uint code);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(IntPtr handle);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetSystemTimes(out long idle, out long kernel, out long user);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);
    }

    // One session's report on its way: <session>.json, held open while a
    // launcher works on it, beside the package.
    internal sealed partial class C3ReportJob : IDisposable
    {
        internal const string Extension = ".json";
        private const string TimeFormat = "yyyyMMddHHmmss";
        private readonly FileStream file;
        private readonly JObject state;
        private bool deleted;

        // The coordinator's own rule (Sessions.ValidNickname).
        [GeneratedRegex(@"^[\p{L}\p{N}_.-]{3,16}\z")]
        internal static partial Regex ValidPlayer { get; }

        private C3ReportJob(FileStream file, JObject state)
        {
            this.file = file;
            this.state = state;
        }

        internal string Session => (string)state["session"]!;
        internal string Log => (string)state["log"]!;
        internal string StartedText => (string)state["started"]!;
        internal DateTime Started => DateTime.ParseExact(StartedText, TimeFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        internal long Boot => (long)state["boot"]!;
        internal bool Packed => state["player"] != null;
        internal string Player => (string)state["player"]!;
        internal string PackagePath => Beside(".zip");
        internal string LoadPath => Beside(".csv");
        private string Beside(string extension) => Path.ChangeExtension(file.Name, extension);

        // The files still to send, the small package first, and where each is.
        internal IReadOnlyList<(string Name, string Path)> Files => ((JArray)state["files"]!)
            .Select(each => ((string)each["name"]!, (string)each["path"]!)).ToArray();

        internal static C3ReportJob Create(string folder, string log, long boot)
        {
            string session = Guid.NewGuid().ToString("N");
            var job = new C3ReportJob(
                new FileStream(Path.Combine(folder, session + Extension), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None),
                new JObject
                {
                    ["session"] = session, ["log"] = log, ["boot"] = boot,
                    ["started"] = DateTime.UtcNow.ToString(TimeFormat, CultureInfo.InvariantCulture)
                });
            job.Save();
            return job;
        }

        // Null for one another launcher holds, or one that does not read,
        // which goes.
        internal static C3ReportJob? Open(string path)
        {
            FileStream file;
            try
            {
                file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            try
            {
                using var reader = new StreamReader(file, Encoding.UTF8, false, 4096, leaveOpen: true);
                var job = new C3ReportJob(file, JObject.Parse(reader.ReadToEnd()));
                if (Guid.TryParseExact((string?)job.state["session"], "N", out _) && job.Log.Length != 0 && job.Started != default && job.Boot > 0 &&
                    (!job.Packed || job.Files.Count >= 0)) return job;
            }
            catch (Exception exception) when (exception is Newtonsoft.Json.JsonException or ArgumentException or FormatException or
                                                  InvalidCastException or NullReferenceException)
            {
            }
            file.Dispose();
            C3SessionReport.TryDelete(path);
            return null;
        }

        internal void Pack(string player, IEnumerable<(string Name, string Path)> recordings)
        {
            state["player"] = player;
            state["files"] = new JArray(recordings.Prepend(("report.zip", PackagePath))
                .Select(each => new JObject { ["name"] = each.Item1, ["path"] = each.Item2 }));
            Save();
        }

        internal void Sent(string name)
        {
            foreach (JToken each in ((JArray)state["files"]!).Where(each => (string?)each["name"] == name).ToArray()) each.Remove();
            if (name == "report.zip") C3SessionReport.TryDelete(PackagePath);
            Save();
        }

        internal void Delete()
        {
            deleted = true;
            C3SessionReport.TryDelete(PackagePath);
            C3SessionReport.TryDelete(LoadPath);
        }

        private void Save()
        {
            byte[] bytes = Encoding.UTF8.GetBytes(state.ToString());
            file.Position = 0;
            file.Write(bytes);
            file.SetLength(bytes.Length);
            file.Flush(flushToDisk: true);
        }

        public void Dispose()
        {
            string path = file.Name;
            file.Dispose();
            if (deleted) C3SessionReport.TryDelete(path);
        }
    }

    // What the reports themselves met, a short file beside them.
    internal sealed class C3ReportNotes(string path, string[] secrets)
    {
        private const long MaximumBytes = 256 * 1024;
        private readonly Lock gate = new();
        internal string[] Secrets => secrets;

        internal void Add(string text)
        {
            foreach (string secret in secrets) text = text.Replace(secret, "[hidden]");
            lock (gate)
            {
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length > MaximumBytes) File.Delete(path);
                    File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
