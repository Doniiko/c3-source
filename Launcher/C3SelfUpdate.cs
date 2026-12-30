// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace C3Launcher
{
    // The coordinator that carries the builds, its password, and the key the
    // builds must be signed with.
    internal sealed record C3UpdateServer(Uri Address, string Token, byte[] PublicKey, C3ServerPin? Pin = null);

    // The coordinator's side of an update (Coordinator/Updates.cs).
    internal sealed class C3UpdateClient : IC3UpdateSource, IDisposable
    {
        private const string TokenHeader = "X-C3-Coordinator-Token";
        private readonly C3UpdateServer server;
        // Straight to the coordinator, as the game goes: looking for a proxy
        // may take longer than the whole question.
        private readonly HttpClient http;
        // The coordinator has another certificate than this build knows, or none.
        private volatile bool plain;

        internal C3UpdateClient(C3UpdateServer server)
        {
            this.server = server;
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10)
            };
            if (server.Pin is { } pin && pin.Names(server.Address))
                handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) => pin.Trusts(certificate?.GetRawCertData());
            http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        // The signed list of the latest build; null where the coordinator carries none.
        internal async Task<byte[]?> LatestAsync(CancellationToken cancellation)
        {
            using HttpResponseMessage response = await SendAsync("updates", 0, cancellation);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            await using Stream content = await response.Content.ReadAsStreamAsync(cancellation);
            using var whole = new MemoryStream();
            byte[] buffer = new byte[64 * 1024];
            for (int read; (read = await content.ReadAsync(buffer, cancellation)) != 0;)
            {
                whole.Write(buffer, 0, read);
                if (whole.Length > C3UpdateManifest.MaximumBytes) throw new InvalidDataException("the list is too large");
            }
            return whole.ToArray();
        }

        public async Task<C3UpdatePiece> OpenAsync(string packedSha256, long from, CancellationToken cancellation)
        {
            HttpResponseMessage response = await SendAsync("updates/" + packedSha256, from, cancellation);
            try
            {
                response.EnsureSuccessStatusCode();
                long start = response.StatusCode == HttpStatusCode.PartialContent ? response.Content.Headers.ContentRange?.From ?? -1 : 0;
                return new C3UpdatePiece(await response.Content.ReadAsStreamAsync(cancellation), start, response);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        // A build is checked by its signature, however it came. So where the
        // certificate does not fit, it still comes in the open: a game that
        // knows the certificate of a server that is no more must be able to
        // fetch the one that knows the next. Nothing else goes this way.
        private async Task<HttpResponseMessage> SendAsync(string path, long from, CancellationToken cancellation)
        {
            Uri secure = server.Pin?.Secure(server.Address) ?? server.Address;
            if (!plain && secure != server.Address)
                try
                {
                    return await SendAsync(secure, path, from, cancellation);
                }
                catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.SecureConnectionError)
                {
                    plain = true;
                }
            return await SendAsync(server.Address, path, from, cancellation);
        }

        private Task<HttpResponseMessage> SendAsync(Uri address, string path, long from, CancellationToken cancellation)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address.AbsoluteUri.TrimEnd('/') + "/api/" + path));
            request.Headers.TryAddWithoutValidation("User-Agent", "c3-launcher");
            if (server.Token.Length != 0) request.Headers.TryAddWithoutValidation(TokenHeader, server.Token);
            if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
            return http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        }

        public void Dispose() => http.Dispose();
    }

    // The step before the game starts: undoes an update that was cut off,
    // asks the coordinator for a newer build and installs it. Whatever goes
    // wrong, the player gets the game they had. Windows only, like the
    // reports, and only where c3.default.json names a key (the archives the
    // owner of a coordinator gives out do, and their readme says so).
    internal static class C3SelfUpdate
    {
        internal enum Outcome
        {
            Continue,
            // C3.exe is another file now, which should start the game.
            Restart,
            // Another launcher is updating this folder and starts the game itself.
            Leave
        }

        // Set for the launcher an update starts: it has nothing to ask.
        internal const string UpdatedVariable = "C3_UPDATED";
        private const string PlayerProcess = "C3Game";
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);

        internal static Outcome Run(string root, C3UpdateServer? server, bool updated)
        {
            var notes = new C3ReportNotes(Path.Combine(root, "update", "update.log"), server is { Token.Length: > 0 } ? new[] { server.Token } : Array.Empty<string>());
            // The log lies in update, which exists once there was an update.
            void Log(string text)
            {
                if (Directory.Exists(Path.Combine(root, "update"))) notes.Add(text);
                Console.Error.WriteLine($"C3 launcher: {text}");
            }
            var updater = new C3Updater(root, Log);
            try
            {
                if (updater.Interrupted)
                {
                    using IDisposable? alone = Lock(updater);
                    if (alone == null) return Outcome.Leave;
                    switch (updater.Recover())
                    {
                        case C3Updater.Recovery.UndoneLauncher:
                            return Outcome.Restart;
                        case C3Updater.Recovery.Broken:
                            Say(C3LauncherTexts.UpdateBroken);
                            return Outcome.Continue;
                    }
                }
                updater.CleanUp();
                if (updated || server == null || updater.Installed(server.PublicKey) is not { } installed) return Outcome.Continue;
                using var client = new C3UpdateClient(server);
                if (Latest(client, server, Log) is not { } latest || latest.Version <= installed.Version) return Outcome.Continue;
                if (C3RunningGame.Runs(PlayerProcess, root))
                {
                    Log($"build {latest} waits: the game runs");
                    return Outcome.Continue;
                }
                using IDisposable? only = Lock(updater);
                if (only == null) return Outcome.Leave;
                // Another launcher may have installed it while this one waited.
                if (updater.Interrupted || updater.Installed(server.PublicKey) is not { } now || now.Version != installed.Version) return Outcome.Continue;
                Log($"build {installed} is installed, {latest} is there");
                return Update(updater, client, latest, installed, root, Log);
            }
            catch (C3UpdateException exception)
            {
                Log($"no update: {exception.Message} {exception.InnerException?.Message}");
                Say(exception.Message);
                return Outcome.Continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log($"no update: {exception.Message}");
                // A folder only administrators write to, for one.
                Say(C3LauncherTexts.UpdateNotInstalled);
                return Outcome.Continue;
            }
        }

        // A launcher that crashed keeps its lock until Windows has cleared it
        // away; one that updates keeps it for longer than this.
        private static IDisposable? Lock(C3Updater updater)
        {
            for (int tries = 0;; tries++)
            {
                if (updater.Lock() is { } held) return held;
                if (tries == 30) return null;
                Thread.Sleep(100);
            }
        }

        // Null without a network or a server: the game starts as it is, and
        // says itself that the coordinator does not answer.
        private static C3UpdateManifest? Latest(C3UpdateClient client, C3UpdateServer server, Action<string> log)
        {
            using var patience = new CancellationTokenSource(Patience);
            try
            {
                byte[]? signed = Task.Run(() => client.LatestAsync(patience.Token)).GetAwaiter().GetResult();
                return signed == null ? null : C3UpdateManifest.Open(signed, server.PublicKey);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
            {
                log($"no answer about updates: {exception.Message}");
                return null;
            }
        }

        private static Outcome Update(C3Updater updater, C3UpdateClient client, C3UpdateManifest latest, C3UpdateManifest installed,
            string root, Action<string> log)
        {
            using var window = new C3ProgressWindow(C3LauncherTexts.UpdateTitle, C3LauncherTexts.UpdateCancelling);
            using var cancellation = new CancellationTokenSource();
            window.Say(C3LauncherTexts.UpdateLooking);
            C3UpdatePlan? plan = null;
            long done = 0;
            Task work = Task.Run(async () =>
            {
                C3UpdatePlan found = updater.Plan(latest, installed);
                cancellation.Token.ThrowIfCancellationRequested();
                Volatile.Write(ref plan, found);
                await updater.FetchAsync(found, client, bytes => Interlocked.Exchange(ref done, bytes), cancellation.Token);
            });
            bool named = false;
            while (!work.IsCompleted)
            {
                if (Volatile.Read(ref plan) is { } found)
                {
                    if (!named) window.Say(C3LauncherTexts.UpdateFetching(found.Bytes));
                    named = true;
                    window.Show(Interlocked.Read(ref done), Math.Max(1, found.Bytes));
                }
                if (window.Cancelled) cancellation.Cancel();
                try
                {
                    work.Wait(100);
                }
                catch (AggregateException)
                {
                    // Thrown below as it is.
                }
            }
            try
            {
                work.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                log("cancelled; what is fetched stays for the next time");
                return Outcome.Continue;
            }
            // Cancelled in the last moment, or started meanwhile from somewhere else.
            if (window.Cancelled || C3RunningGame.Runs(PlayerProcess, root))
            {
                log("fetched, but not installed yet: cancelled, or the game runs");
                return Outcome.Continue;
            }
            window.Say(C3LauncherTexts.UpdateInstalling);
            window.Show(1, 1);
            return updater.Install(plan!) ? Outcome.Restart : Outcome.Continue;
        }

        private static void Say(string text) => C3Dialogs.Create()?.Message(text);
    }
}
