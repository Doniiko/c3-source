// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace C3Launcher
{
    // Bytes of a packed file from Start on; Start is 0 where the source
    // cannot go on from the middle.
    internal sealed record C3UpdatePiece(Stream Content, long Start, IDisposable? Owner = null) : IDisposable
    {
        public void Dispose()
        {
            Content.Dispose();
            Owner?.Dispose();
        }
    }

    internal interface IC3UpdateSource
    {
        Task<C3UpdatePiece> OpenAsync(string packedSha256, long from, CancellationToken cancellation);
    }

    // What changes on this disk: the files to fetch and the installed build's
    // files that the new one no longer has.
    internal sealed record C3UpdatePlan(C3UpdateManifest Manifest, IReadOnlyList<C3UpdateFile> Changed, IReadOnlyList<string> Removed)
    {
        // Two paths with one content are fetched once.
        internal IReadOnlyList<C3UpdateFile> Fetched { get; } = Changed.DistinctBy(file => file.Sha256).ToArray();
        internal long Bytes => Fetched.Sum(file => file.PackedSize);
    }

    // Brings the folder of C3.exe to a signed build. Everything is fetched
    // and checked in update\new first; the game's files are touched only
    // when all of it is there. Then each old file moves to update\old and the
    // new one takes its place, by a journal written before the first move: an
    // update that stops anywhere, by a crash or a lost power, is undone at the
    // next start. A running C3.exe can be renamed but not deleted, so its old
    // copy goes at a later start.
    internal sealed class C3Updater
    {
        internal enum Recovery
        {
            // Nothing was left over.
            None,
            // An interrupted update was undone.
            Undone,
            // The same, and C3.exe itself was put back.
            UndoneLauncher,
            // Files may be missing: the player needs the whole archive.
            Broken
        }

        private const int Together = 4;
        private const long SpareSpace = 128L << 20;
        private readonly string root;
        private readonly Action<string> log;
        private readonly string work, fetched, kept, journal;

        internal C3Updater(string root, Action<string> log)
        {
            this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            this.log = log;
            work = Path.Combine(this.root, "update");
            fetched = Path.Combine(work, "new");
            kept = Path.Combine(work, "old");
            journal = Path.Combine(work, "journal.json");
        }

        // How long a lost connection waits before each next try, and how long
        // a silent one is taken for alive. Tests shorten them.
        internal TimeSpan[] Waits { get; init; } = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8) };
        internal TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(30);

        // Called before each change an installation, or its undoing, makes to
        // the game's files; tests cut the power there.
        internal Action? Step { get; init; }

        // One launcher at a time; null while another one updates this folder.
        // The system lets go of it when the process ends, however it ends.
        internal IDisposable? Lock()
        {
            Directory.CreateDirectory(work);
            try
            {
                return new FileStream(Path.Combine(work, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33 || !OperatingSystem.IsWindows())
            {
                return null;
            }
        }

        internal bool Interrupted => File.Exists(journal);

        // The signed list of the installed build; null for a build that was
        // never packed for players, or one signed with another key.
        internal C3UpdateManifest? Installed(byte[] publicKey)
        {
            string file = Full(C3UpdateManifest.InstalledFile);
            if (!File.Exists(file)) return null;
            try
            {
                return C3UpdateManifest.Open(File.ReadAllBytes(file), publicKey);
            }
            catch (C3UpdateException exception)
            {
                log($"the installed build does not say what it is: {exception.InnerException?.Message}");
                return null;
            }
        }

        // Compares the disk itself, so a file that was changed or lost is
        // brought back too. Only files the installed build brought are ever
        // removed: anything the player put there stays.
        internal C3UpdatePlan Plan(C3UpdateManifest manifest, C3UpdateManifest installed)
        {
            bool[] same = new bool[manifest.Files.Count];
            Parallel.For(0, same.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) }, index =>
            {
                C3UpdateFile file = manifest.Files[index];
                same[index] = Matches(Full(file.Path), file.Size, file.Sha256);
            });
            var paths = manifest.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new C3UpdatePlan(manifest, manifest.Files.Where((_, index) => !same[index]).ToArray(),
                installed.Files.Select(file => file.Path).Where(path => !paths.Contains(path) && File.Exists(Full(path))).ToArray());
        }

        // Fetches what the plan needs into update\new. What is already there,
        // from a try that was cancelled or cut off, is not fetched again.
        internal async Task FetchAsync(C3UpdatePlan plan, IC3UpdateSource source, Action<long> progress, CancellationToken cancellation)
        {
            Directory.CreateDirectory(fetched);
            var wanted = plan.Fetched.SelectMany(file => new[] { file.Sha256, file.PackedSha256 + ".part" }).ToHashSet(StringComparer.Ordinal);
            foreach (string file in Directory.GetFiles(fetched))
                if (!wanted.Contains(Path.GetFileName(file)))
                    Delete(file);
            long needed = plan.Fetched.Where(file => !File.Exists(Staged(file.Sha256))).Sum(file => file.Size + file.PackedSize) + SpareSpace;
            if (FreeSpace() is var free && free < needed) throw new C3UpdateException(C3LauncherTexts.UpdateNoSpace(needed - free));

            long[] done = new long[plan.Fetched.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, done.Length),
                new ParallelOptions { MaxDegreeOfParallelism = Together, CancellationToken = cancellation },
                async (index, stop) => await FetchAsync(plan.Fetched[index], source, bytes =>
                {
                    Interlocked.Exchange(ref done[index], bytes);
                    progress(done.Sum());
                }, stop));
        }

        private async Task FetchAsync(C3UpdateFile file, IC3UpdateSource source, Action<long> progress, CancellationToken cancellation)
        {
            string staged = Staged(file.Sha256), part = Path.Combine(fetched, file.PackedSha256 + ".part");
            if (File.Exists(staged))
            {
                if (Matches(staged, file.Size, file.Sha256))
                {
                    progress(file.PackedSize);
                    return;
                }
                Delete(staged);
            }
            if (file.Size == 0)
            {
                WriteDurably(staged, Array.Empty<byte>());
                return;
            }
            for (int failures = 0, tries = 0;; tries++)
            {
                long had = File.Exists(part) ? new FileInfo(part).Length : 0;
                try
                {
                    if (had > file.PackedSize)
                    {
                        Delete(part);
                        had = 0;
                    }
                    if (had < file.PackedSize) await FetchPieceAsync(file, source, part, had, progress, cancellation);
                    if (!Matches(part, file.PackedSize, file.PackedSha256))
                    {
                        Delete(part);
                        had = file.PackedSize;
                        throw new InvalidDataException("it came damaged");
                    }
                    Unpack(part, staged, file);
                    Delete(part);
                    progress(file.PackedSize);
                    return;
                }
                catch (Exception exception) when (!cancellation.IsCancellationRequested &&
                                                      exception is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
                {
                    cancellation.ThrowIfCancellationRequested();
                    log($"{file.Path}: {exception.GetType().Name}: {exception.Message}");
                    // The server has a newer build by now, or never had this file.
                    bool gone = exception is HttpRequestException { StatusCode: HttpStatusCode.NotFound };
                    // A connection that brought something may go on.
                    if (File.Exists(part) && new FileInfo(part).Length > had) failures = 0;
                    if (gone || failures >= Waits.Length || tries >= 100)
                        throw new C3UpdateException(C3LauncherTexts.UpdateNotFetched, exception);
                    await Task.Delay(Waits[failures++], cancellation);
                }
            }
        }

        private async Task FetchPieceAsync(C3UpdateFile file, IC3UpdateSource source, string part, long had, Action<long> progress,
            CancellationToken cancellation)
        {
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            silence.CancelAfter(Silence);
            using C3UpdatePiece piece = await source.OpenAsync(file.PackedSha256, had, silence.Token);
            if (piece.Start != had && piece.Start != 0) throw new InvalidDataException("a piece from elsewhere");
            await using var output = new FileStream(part, piece.Start == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.None);
            byte[] buffer = new byte[128 * 1024];
            long at = piece.Start;
            while (at < file.PackedSize)
            {
                silence.CancelAfter(Silence);
                int read = await piece.Content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, file.PackedSize - at)), silence.Token);
                if (read == 0) throw new IOException("the connection ended early");
                await output.WriteAsync(buffer.AsMemory(0, read), silence.Token);
                at += read;
                progress(at);
            }
        }

        // The packed bytes are the signed ones by now; what they unpack to is
        // held to the signed size and hash as well.
        private static void Unpack(string part, string staged, C3UpdateFile file)
        {
            string unfinished = staged + ".unpacking";
            using (var input = new GZipStream(new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read), CompressionMode.Decompress))
            using (var output = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = new byte[128 * 1024];
                long size = 0;
                for (int read; (read = input.Read(buffer, 0, buffer.Length)) != 0;)
                {
                    if ((size += read) > file.Size) throw new InvalidDataException("it unpacks to more than it should");
                    hash.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                }
                if (size != file.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Sha256)
                    throw new InvalidDataException("it unpacks to something else");
                // On the disk before the old file goes, not only in memory.
                output.Flush(flushToDisk: true);
            }
            File.Move(unfinished, staged, overwrite: true);
        }

        private sealed record Move(string Path, bool Old, string? New);

        // Puts the fetched files in place. True when C3.exe changed, and the
        // running one should start the new one. A failure puts everything back.
        internal bool Install(C3UpdatePlan plan)
        {
            foreach (C3UpdateFile file in plan.Fetched)
                if (!Matches(Staged(file.Sha256), file.Size, file.Sha256))
                    throw new C3UpdateException(C3LauncherTexts.UpdateNotFetched);
            const string list = "list";
            WriteDurably(Staged(list), plan.Manifest.Signed);

            // C3.exe goes last, so nearly every interruption leaves one that starts.
            var moves = plan.Changed.Where(file => file.Path != C3UpdateManifest.LauncherFile).Select(file => ToMove(file.Path, file.Sha256))
                .Concat(plan.Removed.Select(path => ToMove(path, null)))
                .Append(ToMove(C3UpdateManifest.InstalledFile, list))
                .Concat(plan.Changed.Where(file => file.Path == C3UpdateManifest.LauncherFile).Select(file => ToMove(file.Path, file.Sha256)))
                .ToArray();
            ClearKept();
            Directory.CreateDirectory(kept);
            WriteDurably(journal + ".new", System.Text.Encoding.UTF8.GetBytes(new JObject
            {
                ["version"] = plan.Manifest.Version,
                ["moves"] = new JArray(moves.Select(move => new JObject { ["path"] = move.Path, ["old"] = move.Old, ["new"] = move.New }))
            }.ToString()));
            File.Move(journal + ".new", journal, overwrite: true);
            try
            {
                var uses = moves.Where(move => move.New != null).GroupBy(move => move.New!).ToDictionary(group => group.Key, group => group.Count());
                for (int index = 0; index < moves.Length; index++)
                {
                    Move move = moves[index];
                    string target = Full(move.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    // A content that several paths share is copied for all but the last, before the old file goes.
                    string? staged = move.New == null ? null : Staged(move.New);
                    if (staged != null && --uses[move.New!] > 0)
                    {
                        File.Copy(staged, staged + ".copy", overwrite: true);
                        staged += ".copy";
                    }
                    Step?.Invoke();
                    if (move.Old) Rename(target, Kept(index));
                    Step?.Invoke();
                    if (staged != null) Rename(staged, target);
                }
                Step?.Invoke();
                File.Delete(journal);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                log($"the installation stopped: {exception.Message}");
                if (Recover() == Recovery.Broken) throw new C3UpdateException(C3LauncherTexts.UpdateBroken, exception);
                throw new C3UpdateException(C3LauncherTexts.UpdateNotInstalled, exception);
            }
            log($"installed {plan.Manifest}: {plan.Changed.Count} files changed, {plan.Removed.Count} removed");
            CleanUp(keepFetched: false);
            return moves[^1].Path == C3UpdateManifest.LauncherFile;
        }

        private Move ToMove(string path, string? content) => new(path, File.Exists(Full(path)), content);

        // Undoes what an interrupted installation did, last move first.
        // Whatever it stopped at, a kept old file is the one to have.
        internal Recovery Recover()
        {
            if (!Interrupted) return Recovery.None;
            Move[] moves;
            try
            {
                moves = ((JArray)JObject.Parse(File.ReadAllText(journal))["moves"]!).Select(move =>
                    new Move((string)move["path"]!, (bool)move["old"]!, (string?)move["new"])).ToArray();
                if (moves.Any(move => move.Path != C3UpdateManifest.InstalledFile && !C3UpdateManifest.Allowed(move.Path)))
                    throw new InvalidDataException("a path no update writes");
            }
            catch (Exception exception) when (exception is Newtonsoft.Json.JsonException or InvalidDataException or InvalidCastException or
                                                  NullReferenceException or ArgumentException or FormatException)
            {
                log($"the journal does not read: {exception.Message}");
                bool begun = Directory.Exists(kept) && Directory.EnumerateFileSystemEntries(kept).Any();
                if (begun) return Recovery.Broken;
                Delete(journal);
                return Recovery.None;
            }
            bool launcher = false;
            try
            {
                for (int index = moves.Length - 1; index >= 0; index--)
                {
                    Move move = moves[index];
                    string target = Full(move.Path);
                    bool keeps = File.Exists(Kept(index));
                    if (keeps || !move.Old)
                    {
                        Step?.Invoke();
                        // The new file goes back among the fetched, for the next try.
                        if (File.Exists(target) && move.New != null)
                        {
                            Rename(target, Staged(move.New), overwrite: true);
                            launcher |= move.Path == C3UpdateManifest.LauncherFile;
                        }
                        Step?.Invoke();
                        if (keeps) Rename(Kept(index), target);
                    }
                    else if (!File.Exists(target))
                    {
                        log($"{move.Path} is lost");
                        return Recovery.Broken;
                    }
                }
                File.Delete(journal);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The journal stays, and the next start goes on.
                log($"the last installation is not undone yet: {exception.Message}");
                return Recovery.Broken;
            }
            log("an interrupted installation was undone");
            return launcher ? Recovery.UndoneLauncher : Recovery.Undone;
        }

        // What an update leaves behind; the old copy of a C3.exe that still
        // runs stays until a later start.
        internal void CleanUp(bool keepFetched = true)
        {
            if (Interrupted) return;
            ClearKept();
            if (!keepFetched && Directory.Exists(fetched))
                foreach (string file in Directory.GetFiles(fetched))
                    Delete(file);
        }

        private void ClearKept()
        {
            if (!Directory.Exists(kept)) return;
            foreach (string file in Directory.GetFiles(kept)) Delete(file);
            // One that would not go is out of the way of the next journal's numbers.
            foreach (string file in Directory.GetFiles(kept))
                if (!file.EndsWith(".gone", StringComparison.Ordinal))
                    File.Move(file, Path.Combine(kept, Guid.NewGuid().ToString("N") + ".gone"));
        }

        // A network folder does not say.
        private long FreeSpace()
        {
            try
            {
                return new DriveInfo(root).AvailableFreeSpace;
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
            {
                return long.MaxValue;
            }
        }

        private string Full(string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        private string Staged(string name) => Path.Combine(fetched, name);
        private string Kept(int index) => Path.Combine(kept, index.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // A virus scanner holds a new file for a moment.
        private static void Rename(string from, string to, bool overwrite = false)
        {
            for (int tries = 0;; tries++)
                try
                {
                    File.Move(from, to, overwrite);
                    return;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && tries < 10 && File.Exists(from))
                {
                    Thread.Sleep(100);
                }
        }

        private void Delete(string file)
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        private static void WriteDurably(string file, byte[] content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var stream = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        private static bool Matches(string file, long size, string sha256)
        {
            try
            {
                if (!File.Exists(file) || new FileInfo(file).Length != size) return false;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                return Convert.ToHexStringLower(SHA256.HashData(stream)) == sha256;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
