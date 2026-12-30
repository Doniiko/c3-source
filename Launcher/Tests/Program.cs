// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using C3Launcher;
using Newtonsoft.Json.Linq;

// The updater on folders of its own: dotnet run --project Launcher/Tests/C3Launcher.Tests.csproj -c Release
Console.OutputEncoding = Encoding.UTF8;
string temporary = Path.Combine(Path.GetTempPath(), "c3-update-" + Guid.NewGuid().ToString("N"));
using ECDsa owner = ECDsa.Create(ECCurve.NamedCurves.nistP256), stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
byte[] key = owner.ExportSubjectPublicKeyInfo();
var checks = new List<(string Name, Func<Task> Run)>();
void Add(string name, Func<Task> run) => checks.Add((name, run));

static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
static byte[] Pack(byte[] bytes)
{
    using var packed = new MemoryStream();
    using (var gzip = new GZipStream(packed, CompressionLevel.Fastest)) gzip.Write(bytes);
    return packed.ToArray();
}
static byte[] Noise(int seed, int size)
{
    byte[] bytes = new byte[size];
    new Random(seed).NextBytes(bytes);
    return bytes;
}
static byte[] Words(string text) => Encoding.UTF8.GetBytes(text);

byte[] Sign(JObject list, ECDsa? by = null)
{
    byte[] bytes = Encoding.UTF8.GetBytes(list.ToString());
    return Encoding.UTF8.GetBytes(new JObject
    {
        ["manifest"] = Convert.ToBase64String(bytes), ["signature"] = Convert.ToBase64String((by ?? owner).SignData(bytes, HashAlgorithmName.SHA256))
    }.ToString());
}
static JObject List(long version, Dictionary<string, byte[]> files) => new()
{
    ["product"] = "c3-update-1", ["version"] = version,
    ["files"] = new JArray(files.Select(file => new JObject
    {
        ["path"] = file.Key, ["sha256"] = Hash(file.Value), ["size"] = file.Value.Length,
        ["packedSha256"] = Hash(Pack(file.Value)), ["packedSize"] = Pack(file.Value).Length
    }))
};

Dictionary<string, byte[]> before = new()
{
    ["C3.exe"] = Noise(1, 90_000), ["game/C3Game.exe"] = Noise(2, 50_000), ["game/GameAssembly.dll"] = Noise(3, 400_000),
    ["game/C3Game_Data/level0"] = Noise(4, 10_000), ["game/C3Game_Data/gone.dat"] = Noise(5, 5_000), ["game/same.txt"] = Words("same"),
    ["ПРОЧТИ.txt"] = Words("старый текст")
};
Dictionary<string, byte[]> after = new()
{
    ["C3.exe"] = Noise(11, 95_000), ["game/C3Game.exe"] = Noise(2, 50_000), ["game/GameAssembly.dll"] = Noise(13, 420_000),
    ["game/C3Game_Data/level0"] = Noise(14, 12_000), ["game/C3Game_Data/new/twin1"] = Noise(15, 7_000), ["game/C3Game_Data/new/twin2"] = Noise(15, 7_000),
    ["game/same.txt"] = Words("same"), ["game/empty.dat"] = [], ["ПРОЧТИ.txt"] = Words("новый текст")
};
// What a player has of their own beside and inside the game.
Dictionary<string, byte[]> own = new()
{
    ["c3.json"] = Words("{}"), ["c3.default.json"] = Words("{\"sendReports\": false}"), ["game/mine/addon.luau"] = Words("return 1"), ["notes.txt"] = Words("мои заметки")
};
byte[] signedBefore = Sign(List(20261225100000, before)), signedAfter = Sign(List(20261226100000, after));

string Install()
{
    string root = Path.Combine(temporary, Guid.NewGuid().ToString("N"));
    foreach ((string path, byte[] bytes) in before.Concat(own).Append(new("game/c3.version.json", signedBefore)))
    {
        string file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
    }
    return root;
}
// Everything in the folder but the updater's own.
static string State(string root) => string.Join("\n", Directory.GetFiles(root, "*", SearchOption.AllDirectories)
    .Select(file => (Path: Path.GetRelativePath(root, file).Replace('\\', '/'), Bytes: File.ReadAllBytes(file)))
    .Where(file => !file.Path.StartsWith("update/")).OrderBy(file => file.Path, StringComparer.Ordinal).Select(file => $"{file.Path} {Hash(file.Bytes)}"));
static string Expected(IEnumerable<KeyValuePair<string, byte[]>> files) =>
    string.Join("\n", files.OrderBy(file => file.Key, StringComparer.Ordinal).Select(file => $"{file.Key} {Hash(file.Value)}"));
string old = Expected(before.Concat(own).Append(new("game/c3.version.json", signedBefore)));
string fresh = Expected(after.Concat(own).Append(new("game/c3.version.json", signedAfter)));

C3Updater Updater(string root, Action? step = null) => new(root, _ => { })
{
    Step = step, Waits = [TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)], Silence = TimeSpan.FromMilliseconds(400)
};
C3UpdatePlan PlanOf(C3Updater updater) => updater.Plan(C3UpdateManifest.Open(signedAfter, key), updater.Installed(key)!);
Task Fetch(C3Updater updater, C3UpdatePlan plan, IC3UpdateSource source, CancellationToken stop = default) => updater.FetchAsync(plan, source, _ => { }, stop);
async Task<string> Refused(Func<Task> run)
{
    try
    {
        await run();
    }
    catch (C3UpdateException exception)
    {
        return exception.Message;
    }
    throw new CheckFailed("обновление должно было быть отклонено");
}

Add("обычное обновление: новое, изменённое, убранное, своё не тронуто", async () =>
{
    string root = Install();
    C3Updater updater = Updater(root);
    C3UpdatePlan plan = PlanOf(updater);
    Check.Equal("C3.exe game/GameAssembly.dll game/C3Game_Data/level0 game/C3Game_Data/new/twin1 game/C3Game_Data/new/twin2 game/empty.dat ПРОЧТИ.txt",
        string.Join(' ', plan.Changed.Select(file => file.Path)), "что меняется");
    Check.Equal("game/C3Game_Data/gone.dat", string.Join(' ', plan.Removed), "что убирается");
    var source = new Source(after);
    long shown = 0;
    await updater.FetchAsync(plan, source, bytes => shown = Math.Max(shown, bytes), default);
    Check.Equal(old, State(root), "скачивание не трогает игру");
    Check.Equal(plan.Bytes, shown, "ход загрузки дошёл до конца");
    Check.Equal(5, source.Asked.Count, "одинаковые файлы скачаны один раз");
    Check.True(updater.Install(plan), "C3.exe сменился");
    Check.Equal(fresh, State(root), "после установки");
    Check.Equal(20261226100000L, updater.Installed(key)!.Version, "версия");
    Check.True(!updater.Interrupted && Directory.GetFiles(Path.Combine(root, "update"), "*", SearchOption.AllDirectories).Length == 0, "лишнего не осталось");
    Check.Equal(0, PlanOf(updater).Changed.Count, "второй раз менять нечего");
});

Add("питание пропало на любом шаге: возвращается прежняя игра, потом обновление ставится без сети", async () =>
{
    int stops = 0;
    for (int at = 0;; at++)
    {
        string root = Install();
        int left = at;
        C3Updater cut = Updater(root, () => { if (left-- == 0) throw new PowerCut(); });
        C3UpdatePlan plan = PlanOf(cut);
        await Fetch(cut, plan, new Source(after));
        try
        {
            cut.Install(plan);
            Check.Equal(fresh, State(root), "без остановки всё установлено");
            break;
        }
        catch (PowerCut)
        {
            stops++;
        }
        // The power goes again in the middle of the undoing, at another place each time.
        int again = at % 7;
        try { Updater(root, () => { if (again-- == 0) throw new PowerCut(); }).Recover(); } catch (PowerCut) { }
        C3Updater next = Updater(root);
        Check.True(next.Recover() != C3Updater.Recovery.Broken, $"шаг {at}: откат прошёл");
        Check.Equal(old, State(root), $"шаг {at}: прежняя игра");
        Check.True(!next.Interrupted, $"шаг {at}: журнал закрыт");
        C3UpdatePlan same = PlanOf(next);
        await Fetch(next, same, new Source([]));
        next.Install(same);
        Check.Equal(fresh, State(root), $"шаг {at}: обновилось со второго раза");
    }
    Check.True(stops >= 18, $"проверено остановок: {stops}");
});

Add("файл игры занят: всё возвращается, игра остаётся прежней", async () =>
{
    string root = Install();
    C3Updater updater = Updater(root);
    C3UpdatePlan plan = PlanOf(updater);
    await Fetch(updater, plan, new Source(after));
    using (new FileStream(Path.Combine(root, "game/C3Game_Data/level0"), FileMode.Open, FileAccess.Read, FileShare.Read))
        Check.Equal(C3LauncherTexts.UpdateNotInstalled, await Refused(() => { updater.Install(plan); return Task.CompletedTask; }), "причина");
    Check.Equal(old, State(root), "прежняя игра");
    Check.True(!updater.Interrupted, "журнал закрыт");
    updater.Install(plan);
    Check.Equal(fresh, State(root), "когда файл освободился");
});

Add("подпись: чужой ключ, изменённый список и мусор не проходят", async () =>
{
    byte[] foreign = Sign(List(20261226100000, after), stranger);
    JObject altered = JObject.Parse(Encoding.UTF8.GetString(signedAfter));
    byte[] list = Convert.FromBase64String((string)altered["manifest"]!);
    list[^20] ^= 1;
    altered["manifest"] = Convert.ToBase64String(list);
    JObject bare = JObject.Parse(Encoding.UTF8.GetString(signedAfter));
    bare["signature"] = "";
    foreach (byte[] wrong in new[] { foreign, Encoding.UTF8.GetBytes(altered.ToString()), Encoding.UTF8.GetBytes(bare.ToString()), signedAfter[..^40], [], Words("[]"), Words("<html>") })
        Check.Equal(C3LauncherTexts.UpdateNotTrusted, await Refused(() => { C3UpdateManifest.Open(wrong, key); return Task.CompletedTask; }), "причина");
    string root = Install();
    File.WriteAllBytes(Path.Combine(root, "game/c3.version.json"), foreign);
    Check.True(Updater(root).Installed(key) == null, "сборка с чужой подписью не обновляется");
    File.Delete(Path.Combine(root, "game/c3.version.json"));
    Check.True(Updater(root).Installed(key) == null, "сборка без подписи не обновляется");
});

Add("пути: за пределы игры и в файлы игрока писать нельзя даже с подписью", async () =>
{
    foreach (string path in new[]
             {
                 "../evil.txt", "game/../../evil.txt", "game/../c3.json", "/evil.txt", "C:/evil.txt", "game/C:evil", "game\\evil", "game//evil", "game/", "game",
                 "game/evil.txt:stream", "game/CON", "game/nul.txt", "game/dot.", "game/space ", "game/a\nb", "c3.json", "c3.default.json", "evil.exe", "c3.exe",
                 "other/evil.txt", "GAME/c3game.EXE", "game/c3.version.json", "game/C3.Version.json", "update/journal.json", "game/" + new string('a', 200)
             })
    {
        JObject list = List(20261226100000, after);
        ((JArray)list["files"]!).Add(new JObject { ["path"] = path, ["sha256"] = Hash([1]), ["size"] = 1, ["packedSha256"] = Hash([2]), ["packedSize"] = 1 });
        await Refused(() => { C3UpdateManifest.Open(Sign(list), key); return Task.CompletedTask; });
    }
    foreach ((string field, JToken value) in new (string, JToken)[] { ("product", "other"), ("version", 0), ("version", "20270101000000"), ("files", new JArray()) })
    {
        JObject list = List(20261226100000, after);
        list[field] = value;
        await Refused(() => { C3UpdateManifest.Open(Sign(list), key); return Task.CompletedTask; });
    }
});

Add("связь: обрыв продолжается с того же места, с сервером без продолжения тоже", async () =>
{
    foreach (bool goesOn in new[] { true, false })
    {
        string root = Install();
        C3Updater updater = Updater(root);
        C3UpdatePlan plan = PlanOf(updater);
        var source = new Source(after) { CutAfter = goesOn ? 100_000 : int.MaxValue, Cuts = goesOn ? int.MaxValue : 1, FirstCut = 150_000, GoesOn = goesOn };
        await Fetch(updater, plan, source);
        Check.Equal(goesOn, source.Asked.Any(asked => asked.From > 0 && source.GoesOn), "просили продолжение");
        updater.Install(plan);
        Check.Equal(fresh, State(root), "установлено");
    }
});

Add("связь: испорченное и молчащее не ставится, после отмены докачивается", async () =>
{
    string root = Install();
    C3Updater updater = Updater(root);
    C3UpdatePlan plan = PlanOf(updater);
    Check.Equal(C3LauncherTexts.UpdateNotFetched, await Refused(() => Fetch(updater, plan, new Source(after) { Damage = int.MaxValue })), "всегда испорчено");
    Check.Equal(C3LauncherTexts.UpdateNotFetched, await Refused(() => Fetch(updater, plan, new Source(after) { Silent = true })), "сервер молчит");
    var gone = new Source([]);
    Check.Equal(C3LauncherTexts.UpdateNotFetched, await Refused(() => Fetch(updater, plan, gone)), "файла больше нет");
    Check.True(gone.Asked.GroupBy(asked => asked.Name).All(asks => asks.Count() == 1), "зря не повторяет");
    Check.Equal(old, State(root), "игра прежняя");
    using (var stop = new CancellationTokenSource())
    {
        var slow = new Source(after) { SilentAfter = 200_000 };
        Task run = Fetch(updater, plan, slow, stop.Token);
        await Task.Delay(150);
        stop.Cancel();
        try { await run; throw new CheckFailed("отмена не сработала"); } catch (OperationCanceledException) { }
    }
    Check.Equal(old, State(root), "после отмены игра прежняя");
    var rest = new Source(after) { Damage = 1 };
    await Fetch(updater, plan, rest);
    Check.True(rest.Asked.Any(asked => asked.From > 0), "докачивает");
    Check.True(rest.Asked.Select(asked => asked.Name).Distinct().Count() < 5, "готовое второй раз не качает");
    updater.Install(plan);
    Check.Equal(fresh, State(root), "установлено");
});

Add("распаковка: файл не того размера не ставится", async () =>
{
    foreach (int wrong in new[] { -1, 1 })
    {
        JObject list = List(20261226100000, after);
        JToken file = list["files"]!.First(each => (string)each["path"]! == "game/GameAssembly.dll");
        file["size"] = (long)file["size"]! + wrong;
        string root = Install();
        C3Updater updater = Updater(root);
        C3UpdatePlan plan = updater.Plan(C3UpdateManifest.Open(Sign(list), key), updater.Installed(key)!);
        await Refused(() => Fetch(updater, plan, new Source(after)));
        Check.Equal(old, State(root), "игра прежняя");
    }
});

Add("скачанное подменили на диске до установки: не ставится", async () =>
{
    string root = Install();
    C3Updater updater = Updater(root);
    C3UpdatePlan plan = PlanOf(updater);
    await Fetch(updater, plan, new Source(after));
    File.WriteAllBytes(Path.Combine(root, "update/new", Hash(after["C3.exe"])), Noise(99, 95_000));
    await Refused(() => { updater.Install(plan); return Task.CompletedTask; });
    Check.Equal(old, State(root), "игра прежняя");
});

Add("два запуска сразу: обновляет только один", () =>
{
    string root = Install();
    using (IDisposable? first = Updater(root).Lock())
    {
        Check.True(first != null, "первый");
        Check.True(Updater(root).Lock() == null, "второй ждать не должен");
    }
    using IDisposable? later = Updater(root).Lock();
    Check.True(later != null, "когда первый закончил");
    return Task.CompletedTask;
});

Add("испорченный журнал: честно говорит, что игру нужно распаковать заново", async () =>
{
    string root = Install();
    int left = 5;
    C3Updater cut = Updater(root, () => { if (left-- == 0) throw new PowerCut(); });
    C3UpdatePlan plan = PlanOf(cut);
    await Fetch(cut, plan, new Source(after));
    try { cut.Install(plan); } catch (PowerCut) { }
    File.WriteAllBytes(Path.Combine(root, "update/journal.json"), new byte[500]);
    Check.Equal(C3Updater.Recovery.Broken, Updater(root).Recover(), "после начатой установки");
    string untouched = Install();
    Directory.CreateDirectory(Path.Combine(untouched, "update"));
    File.WriteAllBytes(Path.Combine(untouched, "update/journal.json"), new byte[500]);
    Check.Equal(C3Updater.Recovery.None, Updater(untouched).Recover(), "до первой замены");
    Check.Equal(old, State(untouched), "игра прежняя");
});

Add("отчёты: без согласия нет, ответ спрашивают один раз и хранят у игрока", () =>
{
    string folder = Path.Combine(temporary, "consent"), shipped = Path.Combine(folder, "c3.default.json"), mine = Path.Combine(folder, "user", "c3.json");
    Directory.CreateDirectory(folder);
    File.WriteAllText(shipped, "{\"sendReports\": true}");
    int asked = 0;
    string[] Files() => new[] { mine, shipped }.Where(File.Exists).ToArray();
    bool Allowed(bool? answer) => C3ReportConsent.Allowed(Files(), shipped, mine, () => { asked++; return answer; }, _ => { });
    Check.True(!C3ReportConsent.Given(Files(), shipped), "просьба сборки не согласие");
    Check.True(!Allowed(null) && !File.Exists(mine), "окно не открылось: не шлёт и не запоминает");
    Check.True(!Allowed(false) && !Allowed(true) && asked == 2, "«нет» запомнено и больше не спрашивает");
    Directory.CreateDirectory(Path.GetDirectoryName(mine)!);
    File.WriteAllText(mine, "{\n  // моя папка\n  \"gameRoot\": \"D:/C3\"\n}\n");
    Check.True(Allowed(true) && Allowed(false) && asked == 3 && C3ReportConsent.Given(Files(), shipped), "«да» запомнено");
    Check.True(File.ReadAllText(mine).Contains("// моя папка") && File.ReadAllText(mine).Contains("D:/C3"), "остальное в файле цело");
    File.WriteAllText(shipped, "{\"sendReports\": false}");
    Check.True(!Allowed(true) && asked == 3, "«нет» в файле сборки сильнее");
    File.WriteAllText(shipped, "{\"sendReports\": true}");
    Check.True(!C3ReportConsent.Allowed(new[] { shipped }, shipped, Path.Combine(shipped, "c3.json"), () => true, _ => { }), "ответ не записался: не шлёт");
    return Task.CompletedTask;
});

Add("игра в другой папке: сотни запусков и завершений не принимает за свою", async () =>
{
    if (!OperatingSystem.IsWindows()) return;
    const string name = "C3UpdateTestGame";
    string here = Path.Combine(temporary, "here"), there = Path.Combine(temporary, "there");
    foreach (string folder in new[] { here, there })
    {
        Directory.CreateDirectory(folder);
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Path.Combine(folder, name + ".exe"));
    }
    System.Diagnostics.Process Start(string folder, int seconds) => System.Diagnostics.Process.Start(
        new System.Diagnostics.ProcessStartInfo(Path.Combine(folder, name + ".exe"), $"-n {seconds} 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true })!;
    Check.True(!C3RunningGame.Runs(name, here), "никто не запущен");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    int started = 0, asked = 0, wrong = 0;
    // Half end by themselves, half are killed, and their handles stay open for a while.
    Task[] games = [.. Enumerable.Range(0, 4).Select(lane => Task.Run(async () =>
    {
        var kept = new Queue<System.Diagnostics.Process>();
        while (!stop.IsCancellationRequested)
        {
            System.Diagnostics.Process game = Start(there, 1);
            Interlocked.Increment(ref started);
            if (lane % 2 == 0) { await Task.Delay(5); game.Kill(); } else await game.WaitForExitAsync();
            kept.Enqueue(game);
            if (kept.Count > 5) kept.Dequeue().Dispose();
        }
    }))];
    Task[] askers = [.. Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
    {
        while (!stop.IsCancellationRequested)
        {
            if (C3RunningGame.Runs(name, here)) Interlocked.Increment(ref wrong);
            Interlocked.Increment(ref asked);
        }
    }))];
    await Task.WhenAll([.. games, .. askers]);
    Check.True(started > 100 && asked > 50, $"запусков {started}, вопросов {asked}");
    Check.Equal(0, wrong, $"ошибок из {asked} вопросов при {started} запусках");
    Console.WriteLine($"   запусков {started}, вопросов {asked}, ошибок {wrong}");
    using System.Diagnostics.Process mine = Start(here, 30);
    Check.True(C3RunningGame.Runs(name, here), "своя игра видна");
    mine.Kill();
    await mine.WaitForExitAsync();
    Check.True(!C3RunningGame.Runs(name, here), "своя закрылась");
});

int failed = 0;
await Task.WhenAll(checks.Select(check => Task.Run(async () =>
{
    try
    {
        await check.Run();
        Console.WriteLine($"OK      {check.Name}");
    }
    catch (Exception exception)
    {
        Interlocked.Increment(ref failed);
        Console.WriteLine($"ОШИБКА  {check.Name}: {(exception is CheckFailed ? exception.Message : exception)}");
    }
})));
if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
Console.WriteLine(failed == 0 ? $"Все проверки прошли: {checks.Count}." : $"Не прошло: {failed} из {checks.Count}.");
return failed == 0 ? 0 : 1;

internal sealed class PowerCut : Exception;

internal sealed class CheckFailed(string message) : Exception(message);

internal static class Check
{
    public static void True(bool value, string what)
    {
        if (!value) throw new CheckFailed(what);
    }

    public static void Equal<T>(T wanted, T got, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(wanted, got)) throw new CheckFailed($"{what}: нужно «{wanted}», вышло «{got}»");
    }
}

// A server with the faults of a real one.
internal sealed class Source : IC3UpdateSource
{
    private readonly Dictionary<string, byte[]> files = [];
    private readonly Lock gate = new();
    private readonly HashSet<string> cut = [], damaged = [];

    public Source(Dictionary<string, byte[]> content)
    {
        foreach (byte[] bytes in content.Values)
        {
            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest)) gzip.Write(bytes);
            files[Convert.ToHexStringLower(SHA256.HashData(packed.ToArray()))] = packed.ToArray();
        }
    }

    public List<(string Name, long From)> Asked { get; } = [];
    public bool GoesOn { get; init; } = true;
    public int CutAfter { get; init; } = int.MaxValue;
    public int FirstCut { get; init; } = int.MaxValue;
    public int Cuts { get; init; }
    public int Damage { get; init; }
    public bool Silent { get; init; }
    public int SilentAfter { get; init; } = int.MaxValue;

    public Task<C3UpdatePiece> OpenAsync(string packedSha256, long from, CancellationToken cancellation)
    {
        int limit = int.MaxValue;
        bool spoil;
        lock (gate)
        {
            Asked.Add((packedSha256, from));
            if (Cuts == int.MaxValue) limit = CutAfter;
            else if (Cuts > 0 && cut.Add(packedSha256)) limit = FirstCut;
            spoil = Damage == int.MaxValue || Damage == 1 && damaged.Add(packedSha256);
        }
        if (!files.TryGetValue(packedSha256, out byte[]? bytes)) throw new HttpRequestException("404", null, HttpStatusCode.NotFound);
        if (!GoesOn) from = 0;
        byte[] rest = bytes[(int)from..];
        if (spoil) rest[^1] ^= 0xFF;
        return Task.FromResult(new C3UpdatePiece(new Faulty(rest, limit, Silent ? 0 : SilentAfter), from));
    }

    private sealed class Faulty(byte[] bytes, int limit, int silentAfter) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default)
        {
            if (Position >= silentAfter) await Task.Delay(Timeout.Infinite, cancellation);
            if (Position >= limit) throw new IOException("the connection was reset");
            int most = (int)Math.Min(Math.Min(buffer.Length, 40_000), Math.Min(limit, (long)silentAfter) - Position);
            return await base.ReadAsync(buffer[..most], cancellation);
        }
    }
}
