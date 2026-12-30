// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using C3Runtime;
using Newtonsoft.Json.Linq;

namespace C3Launcher
{
    // C3: finds or asks for the Cossacks 3 folder, finds Steam's Workshop
    // folders and starts the player with them and, on Windows, the saved
    // graphics backend; the player shows the splash and looks for no game or
    // Workshop folder of its own.
    internal static class Program
    {
        private const uint CossacksSteamAppId = 333420;
        private const string GameRootKey = "gameRoot";
        private const string WorkshopRootsKey = "workshopRoots";
        // The environment, not the command line, so the player's own child
        // servers inherit them.
        private const string WorkshopRootsVariable = "C3_WORKSHOP_ROOTS";
        // On macOS the player is Unity's own executable in the same bundle,
        // and the launcher is the bundle's CFBundleExecutable beside it. On
        // Windows the player sits in the game folder (C3ConfigPaths.PlayerFolder),
        // so the launcher is the one executable beside the user's files.
        private static readonly string PlayerName = OperatingSystem.IsWindows() ? Path.Combine("game", "C3Game.exe")
            : OperatingSystem.IsMacOS() ? "C3" : "C3Game.x86_64";

        internal enum Outcome
        {
            Start,
            Cancelled,
            Failed
        }

        // The shell's folder dialog wants a single-threaded apartment.
        [STAThread]
        private static int Main(string[] args)
        {
            string directory = AppContext.BaseDirectory;
            if (args.Length != 0 && args[0] == "match") return Match(Path.Combine(directory, PlayerName), args);
            if (args.Length != 0 && args[0] == C3SessionReport.Word)
                return C3SessionReport.Run(args, AgreedServer(directory, args.Length > 3 ? args[3] : null, ask: false));
            C3CommandLine commandLine = C3CommandLine.Parse(args.Prepend(Environment.ProcessPath ?? PlayerName).ToArray());
            bool headless = commandLine.Has("batchmode") || commandLine.Has("nographics") || commandLine.Has("c3-help");
            var arguments = new List<string>(args);
            string? link = arguments.FirstOrDefault(C3GameLink.IsLink);
            if (!headless && !OperatingSystem.IsMacOS())
            {
                if (Launcher() is { } launcher) C3UrlHandler.Register(launcher, Console.Error.WriteLine);
                if (link != null)
                {
                    arguments.RemoveAll(C3GameLink.IsLink);
                    // A player this user runs already takes the link instead of a second copy.
                    using IC3GameLinkTransport? transport = C3GameLinkTransports.ForUser(OperatingSystem.IsWindows(),
                        Environment.GetEnvironmentVariable, UserConfig() is { } config ? Path.GetDirectoryName(config) : null);
                    if (transport != null && C3GameLinkChannel.Send(transport, link, Grant)) return 0;
                    arguments.AddRange(new[] { "-c3-link", link });
                }
            }
            if (!headless && OperatingSystem.IsWindows())
            {
                bool updated = Environment.GetEnvironmentVariable(C3SelfUpdate.UpdatedVariable) != null;
                Environment.SetEnvironmentVariable(C3SelfUpdate.UpdatedVariable, null);
                switch (C3SelfUpdate.Run(directory, UpdateServer(directory, commandLine), updated))
                {
                    case C3SelfUpdate.Outcome.Restart when !updated:
                        return Restart(args);
                    case C3SelfUpdate.Outcome.Leave:
                        return 0;
                }
            }
            string portable = PortableDirectory(directory, Environment.GetEnvironmentVariable("APPIMAGE"),
                Environment.GetEnvironmentVariable("APPDIR"));
            Func<string?>[] stores = { () => SteamPath.SteamPath.Find(CossacksSteamAppId), C3GogInstallation.Find };
            var environment = new Dictionary<string, string>();
            try
            {
                switch (FindGameRoot(commandLine, directory, portable, stores, headless, out string? gameRoot))
                {
                    case Outcome.Cancelled:
                        return 0;
                    case Outcome.Failed:
                        return 1;
                }
                if (gameRoot != null && !commandLine.Has("c3-game-root")) arguments.AddRange(new[] { "-c3-game-root", gameRoot });
                if (WorkshopRoots(commandLine, directory, portable,
                        () => SteamPath.SteamPath.FindWorkshopRoots(CossacksSteamAppId).Where(Directory.Exists).ToArray()) is { } workshopRoots)
                    environment[WorkshopRootsVariable] = JsonSerializer.Serialize(workshopRoots, C3LauncherJson.Default.StringArray);
            }
            catch (Exception exception) when (exception is Newtonsoft.Json.JsonException or C3CommandLineException)
            {
                // A c3.json that does not parse, such as one with a Windows
                // path's single backslashes. The player reads the same files
                // and arguments, and shows what is wrong with them.
                Console.Error.WriteLine($"C3 launcher: {exception.Message}");
            }
            string? report = null;
            if (!headless)
            {
                if (!commandLine.Has("logFile") && SessionLog() is { } log)
                {
                    arguments.AddRange(new[] { "-logFile", log });
                    report = log;
                }
                if (BackendFlag(commandLine) is { } flag) arguments.Add(flag);
                arguments.AddRange(SplashWindow(commandLine));
            }
            string? named = commandLine.Has("c3-config") ? Path.GetFullPath(commandLine.Required("c3-config")) : null;
            if (!OperatingSystem.IsWindows() || report != null && AgreedServer(directory, named, ask: true) == null) report = null;
            return Start(Path.Combine(directory, PlayerName), arguments, environment, headless,
                player => { if (report != null) C3SessionReport.Watch(player, report, named); });
        }

        // The certificate this build's coordinator answers with, as the player reads it (C3Build.Server).
        private static C3ServerPin? ServerPin() => C3ServerPin.Read(Path.Combine(AppContext.BaseDirectory, "game",
            "C3Game_Data", "StreamingAssets", C3ServerPin.FileName));

        // The coordinator for reports the player agreed to (C3ReportConsent).
        // The question comes once, before the game starts.
        private static C3ReportServer? AgreedServer(string directory, string? named, bool ask)
        {
            if (ReportServer(ConfigFiles(directory, named)) is not { } server) return null;
            string[] files = ConfigFiles(directory, named).ToArray();
            string shipped = Path.Combine(directory, "c3.default.json");
            try
            {
                return (ask
                    ? C3ReportConsent.Allowed(files, shipped, named ?? UserConfig(), C3ReportConsent.Ask, Console.Error.WriteLine)
                    : C3ReportConsent.Given(files, shipped)) ? server : null;
            }
            catch (Exception exception) when (exception is Newtonsoft.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        // The coordinator that takes reports of the sessions; null where the
        // files name none, do not read, or do not ask for reports. The first
        // file that sets a key wins, as for the player.
        private static C3ReportServer? ReportServer(IEnumerable<string> files)
        {
            try
            {
                string[] found = files.ToArray();
                JToken? Value(string key) => found.Select(file => Read(file, key)).FirstOrDefault(value => value != null);
                return Value("sendReports") is { Type: JTokenType.Boolean } asks && (bool)asks &&
                       Value("coordinator") is { Type: JTokenType.String } coordinator &&
                       Uri.TryCreate((string?)coordinator, UriKind.Absolute, out Uri? address) && address.Scheme is "http" or "https"
                    ? new C3ReportServer(address, (string?)Value("coordinatorToken") ?? string.Empty, ServerPin())
                    : null;
            }
            catch (Exception exception) when (exception is Newtonsoft.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        // Where newer builds come from; null where nobody signs any, or the
        // player turned them off with "autoUpdate": false. The key is read
        // only from the file that came with this build.
        private static C3UpdateServer? UpdateServer(string directory, C3CommandLine commandLine)
        {
            try
            {
                string shipped = Path.Combine(directory, "c3.default.json");
                if (!File.Exists(shipped) || Read(shipped, "updateKey") is not { Type: JTokenType.String } key) return null;
                string[] found = ConfigFiles(commandLine, directory).ToArray();
                JToken? Value(string name) => found.Select(file => Read(file, name)).FirstOrDefault(value => value != null);
                if (Value("autoUpdate") is { Type: JTokenType.Boolean } wanted && !(bool)wanted) return null;
                return Value("coordinator") is { Type: JTokenType.String } coordinator &&
                       Uri.TryCreate((string?)coordinator, UriKind.Absolute, out Uri? address) && address.Scheme is "http" or "https"
                    ? new C3UpdateServer(address, (string?)Value("coordinatorToken") ?? string.Empty, Convert.FromBase64String((string)key!), ServerPin())
                    : null;
            }
            catch (Exception exception) when (exception is Newtonsoft.Json.JsonException or IOException or UnauthorizedAccessException or
                                                  FormatException or C3CommandLineException)
            {
                return null;
            }
        }

        // The C3.exe an update put in this one's place, with the same arguments.
        private static int Restart(string[] args)
        {
            string launcher = Path.Combine(AppContext.BaseDirectory, C3UpdateManifest.LauncherFile);
            var start = new ProcessStartInfo(launcher) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
            foreach (string argument in args) start.ArgumentList.Add(argument);
            start.Environment[C3SelfUpdate.UpdatedVariable] = "1";
            try
            {
                using Process process = Process.Start(start)!;
                C3Platform.WindowGrantForeground(process.Id);
                return 0;
            }
            catch (Win32Exception exception)
            {
                C3Dialogs.Create()?.Message(C3LauncherTexts.NotStarted(launcher, exception.Message));
                return 1;
            }
        }

        // Windows starts the player under the launcher, which then exits or,
        // for servers and -c3-help, waits and returns its exit code. Elsewhere
        // the launcher becomes the player: an AppImage stays mounted and macOS
        // keeps one process for the app.
        private static int Start(string player, List<string> arguments, Dictionary<string, string> environment, bool headless,
            Action<int> started)
        {
            string error;
            if (OperatingSystem.IsWindows())
            {
                var start = new ProcessStartInfo(player)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Environment.CurrentDirectory
                };
                foreach (string argument in arguments) start.ArgumentList.Add(argument);
                foreach ((string name, string value) in environment) start.Environment[name] = value;
                try
                {
                    using Process process = Process.Start(start)!;
                    if (!headless)
                    {
                        // The launcher holds the foreground the user gave it
                        // and exits before the player's window opens; the
                        // player takes the foreground with this grant.
                        C3Platform.WindowGrantForeground(process.Id);
                        started(process.Id);
                        return 0;
                    }
                    process.WaitForExit();
                    return process.ExitCode;
                }
                catch (Win32Exception exception)
                {
                    error = exception.Message;
                }
            }
            else
            {
                error = new Win32Exception(Exec(player, arguments, environment)).Message;
            }

            string message = C3LauncherTexts.NotStarted(player, error);
            Console.Error.WriteLine(message);
            if (!headless)
            {
                C3Dialogs? dialogs = C3Dialogs.Create();
                dialogs?.Message(message);
            }
            return 1;
        }

        // `C3 match`: a match file's views need no game, window or splash.
        // The player reads it in batch mode with its log in a file of its
        // own. Its scripts cannot write to its stdout or stderr, which the
        // engine points at that log, so it writes to two pipes the launcher
        // hands it (RunPiped) instead. On Windows, where neither executable
        // is a console program, the launcher's own are the console it was
        // started from when nothing redirects them.
        private static int Match(string player, string[] args)
        {
            var arguments = new List<string>(args);
            if (OperatingSystem.IsWindows()) C3Platform.ConsoleAttachParent();
            arguments.Insert(1, C3MatchPipes);
            arguments.AddRange(new[] { "-batchmode", "-nographics" });
            if (!args.Contains("-logFile", StringComparer.OrdinalIgnoreCase) && MatchLog() is { } log)
                arguments.AddRange(new[] { "-logFile", log });
            var start = new ProcessStartInfo(player) { WorkingDirectory = Environment.CurrentDirectory };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            try
            {
                using Stream output = Console.OpenStandardOutput(), error = Console.OpenStandardError();
                return RunPiped(start, output, error);
            }
            catch (Exception exception) when (exception is Win32Exception or IOException)
            {
                Console.Error.WriteLine($"Could not run {player}: {exception.Message}");
                return 1;
            }
        }

        // The player's word for the pipes' handshake (C3MatchReports.Pipes).
        private const string C3MatchPipes = "--pipes";

        // Starts a child with two inheritable pipes, their handle numbers on
        // its first two stdin lines (C3ServerControl.ReadChildOutputHandle),
        // and copies what it writes to them to output and error as it comes.
        // Returns its exit code.
        internal static int RunPiped(ProcessStartInfo start, Stream output, Stream error)
        {
            using var report = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            using var problems = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            start.UseShellExecute = false;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            using Process process = Process.Start(start)!;
            // The child holds its own copies now; with ours gone, each pipe
            // ends when the child closes it or exits.
            string reportHandle = report.GetClientHandleAsString(), problemsHandle = problems.GetClientHandleAsString();
            report.DisposeLocalCopyOfClientHandle();
            problems.DisposeLocalCopyOfClientHandle();
            // The engine writes its own lines to the player's stdout and
            // stderr, which its log holds too: they are dropped.
            Task[] copies =
            {
                report.CopyToAsync(output), problems.CopyToAsync(error),
                process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null)
            };
            process.StandardInput.WriteLine(reportHandle);
            process.StandardInput.WriteLine(problemsHandle);
            process.StandardInput.Close();
            process.WaitForExit();
            Task.WaitAll(copies);
            return process.ExitCode;
        }

        // The player's log for match reports, one file the next report
        // replaces; none where the folder cannot be made, and the player
        // writes Player.log.
        private static string? MatchLog()
        {
            string? unity = UnityLogFolder();
            if (unity == null) return null;
            string folder = Path.Combine(unity, "C3", "C3", C3SessionLogs.FolderName);
            try
            {
                Directory.CreateDirectory(folder);
                return Path.Combine(folder, "Match.log");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"C3 launcher: cannot use {folder}: {exception.Message}");
                return null;
            }
        }

        // The running player comes to the front with the link.
        private static void Grant(int process)
        {
            if (OperatingSystem.IsWindows()) C3Platform.WindowGrantForeground(process);
        }

        // What links start: the AppImage, not its mount, which moves each run.
        private static string? Launcher()
        {
            string? image = Environment.GetEnvironmentVariable("APPIMAGE");
            return OperatingSystem.IsLinux() && !string.IsNullOrEmpty(image) ? image : Environment.ProcessPath;
        }

        // Returns only when the exec fails, with its error. .NET keeps its
        // own copy of the environment, so the player's is passed whole.
        private static int Exec(string path, List<string> arguments, Dictionary<string, string> environment)
        {
            var argv = new IntPtr[arguments.Count + 2];
            argv[0] = Marshal.StringToCoTaskMemUTF8(path);
            for (int index = 0; index < arguments.Count; index++) argv[index + 1] = Marshal.StringToCoTaskMemUTF8(arguments[index]);
            var variables = new Dictionary<string, string>();
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                variables[(string)entry.Key] = (string?)entry.Value ?? string.Empty;
            foreach ((string name, string value) in environment) variables[name] = value;
            var envp = new IntPtr[variables.Count + 1];
            int next = 0;
            foreach ((string name, string value) in variables) envp[next++] = Marshal.StringToCoTaskMemUTF8($"{name}={value}");
            return C3Platform.Exec(argv[0], argv, envp);
        }

        // The folder a player keeps a copy of the game and its Workshop items
        // in, beside what they start: C3.exe's folder on Windows, the one
        // holding the app bundle on macOS, the AppImage's on Linux (its mount
        // moves each run) and the launcher's own for a plain Linux folder.
        internal static string PortableDirectory(string executableDirectory, string? appImage, string? appDirectory)
        {
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(executableDirectory));
            if (!string.IsNullOrEmpty(appImage) && Path.IsPathRooted(appImage) && !string.IsNullOrEmpty(appDirectory))
            {
                // A variable inherited from another image names no folder of this launcher.
                string mount = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
                if (directory == mount || directory.StartsWith(mount + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    return Path.GetDirectoryName(appImage)!;
            }
            DirectoryInfo macOS = new(directory);
            if (macOS.Name == "MacOS" && macOS.Parent is { Name: "Contents", Parent: { } bundle } &&
                bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && bundle.Parent is { } holder)
                return holder.FullName;
            return directory;
        }

        // The root to hand the player: gameRoot from the player's sources in
        // its order, else a data folder in the portable folder, else the
        // first valid store copy. Without one a
        // player picks a folder, saved into the file that named a wrong one or
        // the per-user c3.json. A wrong root on the command line or in the
        // environment, or one a server or a display-less start cannot pick, goes
        // to the player, which reports it.
        internal static Outcome FindGameRoot(C3CommandLine commandLine, string directory, string portable,
            IEnumerable<Func<string?>> stores, bool headless, out string? gameRoot)
        {
            (string? configured, string? file) = Configured(commandLine, directory);
            gameRoot = null;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                if (Valid(configured))
                {
                    gameRoot = Path.GetFullPath(configured);
                    return Outcome.Start;
                }
                if (file == null || headless) return Outcome.Start;
            }
            else
            {
                gameRoot = stores.Prepend(() => portable).Select(Discover)
                    .FirstOrDefault(found => found != null && Valid(found));
                if (gameRoot != null || headless) return Outcome.Start;
                file = commandLine.Has("c3-config") ? Path.GetFullPath(commandLine.Required("c3-config")) : UserConfig();
            }

            C3Dialogs? dialogs = C3Dialogs.Create();
            if (file == null || dialogs == null) return Outcome.Start;
            dialogs.Message(C3LauncherTexts.NotFound,
                error: false);
            while (true)
            {
                string? picked;
                try
                {
                    picked = dialogs.PickFolder();
                }
                catch (InvalidOperationException exception)
                {
                    dialogs.Message(C3LauncherTexts.SetByHand(exception.Message, GameRootKey, file));
                    return Outcome.Failed;
                }
                if (picked == null)
                {
                    dialogs.Message(C3LauncherTexts.Cancelled(GameRootKey, file));
                    return Outcome.Cancelled;
                }
                if (C3GameRoot.Find(picked) is { } found)
                {
                    try
                    {
                        Save(file, found);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // A c3.json beside a launcher in a folder only
                        // administrators write to: this start still has the
                        // folder, the next one asks again.
                        dialogs.Message(C3LauncherTexts.NotSaved(file, exception.Message));
                    }
                    gameRoot = found;
                    return Outcome.Start;
                }
                dialogs.Message(C3LauncherTexts.WrongFolder(picked, C3GameRoot.Marker));
            }
        }

        // A workshop folder in the portable folder, in place of Steam's, else
        // every Workshop folder of the game in the libraries Steam lists, for
        // the player to read beside the one in the game's own library; none
        // where the command line, the environment or a file names them.
        internal static string[]? WorkshopRoots(C3CommandLine commandLine, string directory, string portable,
            Func<string[]?> steam)
        {
            if (commandLine.Has("c3-workshop-root") ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(WorkshopRootsVariable)) ||
                ConfigFiles(commandLine, directory).Any(file => Read(file, WorkshopRootsKey) != null))
                return null;
            string beside = Path.Combine(portable, "workshop");
            if (Directory.Exists(beside)) return new[] { beside };
            string[]? roots = Discover(steam);
            return roots is { Length: > 0 } ? roots : null;
        }

        // A store whose files do not read is passed over: the player can
        // still pick the folder.
        private static T? Discover<T>(Func<T?> find) where T : class
        {
            try
            {
                return find();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                  InvalidDataException or InvalidOperationException or
                                                  Gameloop.Vdf.VdfException or DllNotFoundException)
            {
                Console.Error.WriteLine($"C3 launcher: {exception.Message}");
                return null;
            }
        }

        private static bool Valid(string root) => File.Exists(Path.Combine(Path.GetFullPath(root), C3GameRoot.Marker));

        // gameRoot as the player merges it, and the file that set it (none
        // for the command line and the environment).
        private static (string? Root, string? File) Configured(C3CommandLine commandLine, string directory)
        {
            if (commandLine.Has("c3-game-root")) return (commandLine.Required("c3-game-root"), null);
            string? environment = Environment.GetEnvironmentVariable("C3_GAME_ROOT");
            if (!string.IsNullOrEmpty(environment)) return (environment, null);

            foreach (string file in ConfigFiles(commandLine, directory))
                if (Read(file, GameRootKey) is { Type: JTokenType.String } root)
                    return ((string?)root, file);
            return (null, null);
        }

        // The player's files that exist, the one whose keys win first.
        private static IEnumerable<string> ConfigFiles(C3CommandLine commandLine, string directory) =>
            ConfigFiles(directory, commandLine.Has("c3-config") ? Path.GetFullPath(commandLine.Required("c3-config")) : null);

        private static IEnumerable<string> ConfigFiles(string directory, string? named = null)
        {
            string?[] files =
            {
                named ?? Path.Combine(directory, "c3.json"),
                named != null ? null : UserConfig(),
                Path.Combine(directory, "c3.default.json")
            };
            foreach (string? file in files)
                if (file != null && File.Exists(file))
                    yield return file;
        }

        // This session's log in Logs, in the folder Unity writes Player.log
        // to for this product; none where the folder cannot be made, and the
        // player writes Player.log.
        private static string? SessionLog()
        {
            string? unity = UnityLogFolder();
            if (unity == null) return null;
            string folder = Path.Combine(unity, "C3", "C3", C3SessionLogs.FolderName);
            var failures = new List<string>();
            try
            {
                string log = C3SessionLogs.Start(folder, DateTime.Now, C3SessionLogs.SessionLogsKept, failures);
                foreach (string failure in failures) Console.Error.WriteLine($"C3 launcher: cannot delete {failure}");
                return log;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"C3 launcher: cannot use {folder}: {exception.Message}");
                return null;
            }
        }

        // Where Unity's player logs go, above the company and product folders.
        private static string? UnityLogFolder()
        {
            if (OperatingSystem.IsWindows())
                return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low";
            string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(xdg)) return Path.Combine(xdg, "unity3d");
            string? home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home)) return null;
            if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Logs");
            return Path.Combine(home, ".config", "unity3d");
        }

        // The per-user c3.json, as C3Config.UserConfigDirectory places it.
        private static string? UserConfig()
        {
            static string? Under(string? root, params string[] parts) =>
                string.IsNullOrEmpty(root) || !Path.IsPathRooted(root) ? null : Path.Combine(parts.Prepend(root).ToArray());

            string? directory = OperatingSystem.IsWindows() ? Under(Environment.GetEnvironmentVariable("APPDATA"), "C3")
                : OperatingSystem.IsMacOS() ? Under(Environment.GetEnvironmentVariable("HOME"), "Library", "Application Support", "C3")
                : Under(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"), "c3") ??
                  Under(Environment.GetEnvironmentVariable("HOME"), ".config", "c3");
            return directory == null ? null : Path.Combine(directory, "c3.json");
        }

        // Parsed as the player parses it (C3ConfigSources), so both accept
        // the same files.
        private static JToken? Read(string file, string key)
        {
            try
            {
                return JObject.Parse(File.ReadAllText(file))[key];
            }
            catch (Newtonsoft.Json.JsonException exception)
            {
                throw new Newtonsoft.Json.JsonException($"{file} is not a JSON object: {exception.Message}", exception);
            }
        }

        private static void Save(string file, string gameRoot)
        {
            string? text = File.Exists(file) ? File.ReadAllText(file) : null;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, C3ConfigFile.WithValue(text, GameRootKey, gameRoot));
        }

        // The player's user database: Unity's per-user data folder on
        // Windows under the company and product names in ProjectSettings
        // (C3UserData), the file of the launcher's build kind.
        internal static string UserDatabaseFile()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(Path.GetDirectoryName(local)!, "LocalLow", "C3", "C3", C3UserDatabase.FileName(Production));
        }

        // The launcher's build kind, as the player's: the C3BuildKind
        // property compiles Production in (C3Launcher.csproj).
        internal const bool Production =
#if C3_BUILD_PRODUCTION
            true;
#else
            false;
#endif

        // The settings the player saved, read with Windows's own SQLite.
        // Servers open no user database.
        private static string? SavedSettings()
        {
            C3GogInstallation.InitializeSqlite();
            var database = new C3UserDatabase(UserDatabaseFile(), Console.Error.WriteLine);
            return new C3SqliteSettingsStorage(database).Read(C3SettingsKeys.Settings);
        }

        // The engine flag of the saved backend on Windows, the one platform
        // with a choice; none for Automatic, explicit flags, or settings that
        // do not read, where the player starts on Unity's default.
        private static string? BackendFlag(C3CommandLine commandLine)
        {
            if (!OperatingSystem.IsWindows()) return null;
            if (commandLine.Keys.Any(key => key.StartsWith("force-", StringComparison.OrdinalIgnoreCase))) return null;
            try
            {
                string? json = commandLine.Has("c3-settings-file")
                    ? File.ReadAllText(commandLine.Required("c3-settings-file"))
                    : SavedSettings();
                if (json == null) return null;
                using JsonDocument settings = JsonDocument.Parse(json);
                if (!settings.RootElement.TryGetProperty("GraphicsBackend", out JsonElement backend)) return null;
                // C3GraphicsBackend's values; Windows players offer these two.
                return backend.GetInt32() switch
                {
                    1 => "-force-d3d11",
                    2 => "-force-d3d12",
                    _ => null
                };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                  JsonException or InvalidOperationException or FormatException or
                                                  C3CommandLineException)
            {
                return null;
            }
        }

        // The original's helloscreen.bmp, which the player's splash shows.
        private const int SplashWidth = 480, SplashHeight = 280;

        // Every start fits the window to the splash's size on the display's
        // scale, borderless via -popupwindow on Windows and X11, and the
        // player applies the saved window mode once the splash closes. macOS
        // keeps its titled frame so AppKit's fullscreen mouse handling stays
        // intact. None where the command line sets the window, or without X11,
        // which the Linux player draws on.
        private static string[] SplashWindow(C3CommandLine commandLine)
        {
            string[] window = { "screen-width", "screen-height", "screen-fullscreen", "window-mode", "popupwindow", "monitor", "c3-splash-window" };
            if (window.Any(commandLine.Has)) return Array.Empty<string>();
            if (OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
                return Array.Empty<string>();
            // The main display's, which the player's window opens on unless
            // Unity saved another; the player corrects the size without an
            // animation where it differs.
            float scale = C3Platform.DisplayScale();
            scale = scale > 0 ? Math.Clamp(scale, 0.5f, 8f) : 1;
            // Unity's own keys may still hold a fullscreen window.
            var arguments = new List<string> { "-c3-splash-window", "-screen-fullscreen", "0" };
            if (!OperatingSystem.IsMacOS()) arguments.Add("-popupwindow");
            arguments.AddRange(new[]
            {
                "-screen-width", ((int)MathF.Round(SplashWidth * scale)).ToString(),
                "-screen-height", ((int)MathF.Round(SplashHeight * scale)).ToString()
            });
            return arguments.ToArray();
        }
    }

    // NativeAOT trims reflection: the source generator writes the serializer.
    [System.Text.Json.Serialization.JsonSerializable(typeof(string[]))]
    internal sealed partial class C3LauncherJson : System.Text.Json.Serialization.JsonSerializerContext
    {
    }
}
