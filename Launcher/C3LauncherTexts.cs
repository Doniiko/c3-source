// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Runtime.InteropServices;

namespace C3Launcher
{
    // What the launcher's windows say, before any game settings are read:
    // Russian where the system's interface or its regional format is Russian,
    // else English.
    internal static partial class C3LauncherTexts
    {
        private const int RussianLanguage = 0x19;

        internal static readonly bool Russian = IsRussian();

        public static string FolderPrompt => Russian
            ? "Выберите папку «Казаков 3», ту, внутри которой лежит папка data."
            : "Pick the Cossacks 3 folder, the one that holds its data folder.";

        public static string NotFound => Russian
            ? "Для игры нужны установленные «Казаки 3», а найти их не удалось.\n" + FolderPrompt
            : "The game needs an installed Cossacks 3 and found none.\n" + FolderPrompt;

        public static string NoFolderDialog(string reason) => Russian
            ? $"Не удалось открыть окно выбора папки: {reason}"
            : $"No folder dialog could open: {reason}";

        public static string NoDialogProgram => Russian
            ? "не запускаются ни zenity, ни kdialog"
            : "neither zenity nor kdialog runs";

        public static string SetByHand(string problem, string key, string file) => Russian
            ? $"{problem}.\n\nВпишите папку «Казаков 3», внутри которой лежит папка data, в строку \"{key}\" файла\n{file}"
            : $"{problem}.\n\nSet \"{key}\" in\n{file}\nto the Cossacks 3 folder, the one that holds its data folder.";

        public static string Cancelled(string key, string file) => Russian
            ? $"Без папки «Казаков 3» игра не запустится.\n\nЗапустите её ещё раз и выберите папку или впишите \"{key}\" в файл\n{file}"
            : $"The game cannot start without the Cossacks 3 folder.\n\nStart it again to pick the folder, or set \"{key}\" in\n{file}";

        public static string NotSaved(string file, string reason) => Russian
            ? $"Не удалось записать папку «Казаков 3» в файл\n{file}\n\n{reason}"
            : $"The Cossacks 3 folder could not be saved in\n{file}\n\n{reason}";

        public static string WrongFolder(string picked, string marker) => Russian
            ? $"В папке {picked} нет файла {marker}.\n{FolderPrompt}"
            : $"{picked} has no {marker}.\n{FolderPrompt}";

        public static string NotStarted(string player, string error) => Russian
            ? $"Не удалось запустить {player}: {error}"
            : $"Could not start {player}: {error}";

        public static string ReportsTitle => Russian ? "Отчёты об игре" : "Game reports";

        public static string ReportsQuestion => Russian
            ? "Отправлять отчёты об игре на сервер этой сборки? Они помогают находить вылеты и причины тормозов.\n\n" +
              "После выхода из игры отправятся:\n" +
              "• журнал игры: ваше имя в игре, процессор, видеокарта, память, версия Windows, ошибки;\n" +
              "• насколько были заняты процессор и память;\n" +
              "• при вылете: файлы сбоя и записи Windows о нём;\n" +
              "• записи сетевых матчей вместе с чатом, если комнату создавали вы.\n\n" +
              "На игру ответ не влияет. Изменить его можно позже, как написано в файле «ПРОЧТИ.txt»."
            : "Send reports about the game to this build's server? They help to find crashes and slowdowns.\n\n" +
              "After you leave the game it would send:\n" +
              "• the game's log: your name in the game, processor, graphics card, memory, Windows version, errors;\n" +
              "• how busy the processor and the memory were;\n" +
              "• after a crash: the crash files and what Windows noted about it;\n" +
              "• recordings of online matches, chat included, if you created the room.\n\n" +
              "Your answer does not affect the game. ПРОЧТИ.txt says how to change it later.";

        public static string UpdateTitle => Russian ? "Обновление игры" : "Updating the game";

        public static string UpdateLooking => Russian ? "Вышла новая версия, сверяю файлы..." : "A new version is out, comparing files...";

        public static string UpdateFetching(long bytes) => Russian
            ? $"Скачиваю новую версию: {Megabytes(bytes)} МБ"
            : $"Downloading the new version: {Megabytes(bytes)} MB";

        public static string UpdateInstalling => Russian ? "Устанавливаю..." : "Installing...";

        public static string UpdateCancelling => Russian ? "Отменяю, запустится прежняя версия..." : "Cancelling, the version you have will start...";

        public static string UpdateNotTrusted => Russian
            ? "Сервер прислал обновление без верной подписи. Оно не установлено, запустится прежняя версия.\n\nСообщите тому, кто дал вам игру."
            : "The server sent an update without a valid signature. It was not installed, and the version you have will start.\n\nTell whoever gave you the game.";

        public static string UpdateNotFetched => Russian
            ? "Не удалось скачать обновление. Запустится прежняя версия, но играть по сети с теми, кто обновился, она не сможет.\n\nСкачанное сохранено: при следующем запуске загрузка продолжится."
            : "The update could not be downloaded. The version you have will start, but it cannot join players who updated.\n\nWhat arrived is kept, and the next start goes on from there.";

        public static string UpdateNotInstalled => Russian
            ? "Не удалось установить обновление: файлы игры заняты или папка закрыта для записи. Запустится прежняя версия.\n\nЗакройте игру и запустите её ещё раз."
            : "The update could not be installed: the game's files are in use, or its folder cannot be written to. The version you have will start.\n\nClose the game and start it again.";

        public static string UpdateNoSpace(long bytes) => Russian
            ? $"Для обновления не хватает места на диске: освободите ещё {Megabytes(bytes)} МБ. Запустится прежняя версия."
            : $"The update needs {Megabytes(bytes)} MB more of free disk space. The version you have will start.";

        public static string UpdateBroken => Russian
            ? "Прошлое обновление прервалось, и вернуть прежние файлы не получилось.\n\nЗакройте игру и запустите её ещё раз. Если не поможет, распакуйте архив с игрой заново."
            : "The last update was interrupted, and the old files could not be put back.\n\nClose the game and start it again. If that does not help, unpack the game's archive again.";

        private static long Megabytes(long bytes) => Math.Max(1, (bytes + (1 << 19)) >> 20);

        private static bool IsRussian()
        {
            // The launcher runs without culture data (InvariantGlobalization),
            // so the system itself is asked.
            if (OperatingSystem.IsWindows())
                return (GetUserDefaultUILanguage() & 0x3FF) == RussianLanguage || (GetUserDefaultLCID() & 0x3FF) == RussianLanguage;
            foreach (string name in new[] { "LC_ALL", "LC_MESSAGES", "LANG" })
                if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                    return value.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        [LibraryImport("kernel32.dll")]
        private static partial ushort GetUserDefaultUILanguage();

        [LibraryImport("kernel32.dll")]
        private static partial uint GetUserDefaultLCID();
    }
}
