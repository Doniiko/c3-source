// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace C3Launcher
{
    // The coordinator that takes the reports, and its password.
    internal sealed record C3ReportServer(Uri Address, string Token, C3ServerPin? Pin = null)
    {
        internal string[] Secrets => Token.Length == 0 ? Array.Empty<string>() : new[] { Token };
    }

    // Sends the files of a job in pieces (Coordinator/Reports.cs). The
    // coordinator says how much of a file it has, so a file goes on where an
    // earlier try, or an earlier session, stopped.
    internal sealed class C3ReportSender : IDisposable
    {
        private const string TokenHeader = "X-C3-Coordinator-Token";
        private const int PieceBytes = 512 * 1024;
        private static readonly int[] WaitSeconds = { 3, 10, 30, 60 };
        private readonly HttpClient http;
        private readonly C3ReportServer server;
        private readonly C3ReportNotes notes;
        private bool? takes;

        internal C3ReportSender(C3ReportServer server, C3ReportNotes notes)
        {
            this.server = server;
            this.notes = notes;
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            if (server.Pin is { } pin && pin.Names(server.Address))
                handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) => pin.Trusts(certificate?.RawData);
            http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
        }

        private enum Outcome
        {
            Sent,
            // It will never be taken: too large, gone, or not a report.
            Refused,
            // Another time: no network, a full server, a game that started.
            Later
        }

        // Sends the job's package and, with recordings, the match files, which
        // never travel while a game runs. Whether a next job is worth trying.
        internal async Task<bool> SendAsync(C3ReportJob job, bool recordings)
        {
            if (!await TakesAsync()) return false;
            foreach ((string name, string path) in job.Files)
            {
                bool recording = name != "report.zip";
                if (recording && !recordings) continue;
                switch (await SendAsync(job, name, path, recording))
                {
                    case Outcome.Later:
                        return false;
                    case Outcome.Sent when File.Exists(path + "-wal") && recording:
                        // The server of a match that crashed left its last
                        // seconds in the journal.
                        if (await SendAsync(job, name + "-wal", path + "-wal", recording) == Outcome.Later) return false;
                        break;
                }
                job.Sent(name);
            }
            if (job.Files.Count == 0) job.Delete();
            return true;
        }

        // A coordinator without this feature (an older one, the authors' own)
        // gets nothing.
        private async Task<bool> TakesAsync()
        {
            if (takes is { } known) return known;
            try
            {
                using HttpResponseMessage response = await CallAsync(HttpMethod.Get, "me", null);
                takes = response.IsSuccessStatusCode && (bool?)JObject.Parse(await response.Content.ReadAsStringAsync())["reports"] == true;
                if (takes == false) notes.Add($"the coordinator takes no reports (HTTP {(int)response.StatusCode})");
                return takes.Value;
            }
            catch (Exception exception) when (Passing(exception) || exception is Newtonsoft.Json.JsonException or InvalidCastException)
            {
                notes.Add($"no coordinator: {exception.Message}");
                return false;
            }
        }

        private async Task<Outcome> SendAsync(C3ReportJob job, string name, string path, bool waitsForGames)
        {
            FileStream file;
            try
            {
                file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                bool gone = exception is FileNotFoundException or DirectoryNotFoundException;
                if (!gone) notes.Add($"{name}: {exception.Message}");
                return gone ? Outcome.Refused : Outcome.Later;
            }
            using (file)
            {
                long size = file.Length, at = 0;
                if (size == 0) return Outcome.Refused;
                byte[] piece = new byte[PieceBytes];
                int failures = 0, length = 0;
                while (true)
                {
                    if (waitsForGames && C3SessionReport.GameRuns()) return Outcome.Later;
                    try
                    {
                        string query = string.Create(CultureInfo.InvariantCulture,
                            $"reports/{job.Session}/{name}?player={Uri.EscapeDataString(job.Player)}&started={job.StartedText}&at={at}&size={size}");
                        // The first, empty piece asks how much is there.
                        using HttpResponseMessage response = await CallAsync(HttpMethod.Post, query, new ByteArrayContent(piece, 0, length));
                        if (response.IsSuccessStatusCode)
                        {
                            JObject answer = JObject.Parse(await response.Content.ReadAsStringAsync());
                            long have = (long?)answer["have"] ?? -1;
                            if ((bool?)answer["done"] == true)
                            {
                                notes.Add($"sent {name} of {job.Session}, {size / 1024} KB");
                                return Outcome.Sent;
                            }
                            if (have < 0 || have >= size) return Outcome.Later;
                            if (length != 0 && have <= at && ++failures > WaitSeconds.Length) return Outcome.Later;
                            if (have > at) failures = 0;
                            at = have;
                            file.Position = at;
                            length = await file.ReadAtLeastAsync(piece, (int)Math.Min(PieceBytes, size - at), throwOnEndOfStream: false);
                            if (length == 0) return Outcome.Later;
                            length = (int)Math.Min(length, size - at);
                            continue;
                        }
                        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
                        {
                            notes.Add($"{name}: refused (HTTP {(int)response.StatusCode})");
                            return Outcome.Refused;
                        }
                        if ((int)response.StatusCode < 500 && response.StatusCode != HttpStatusCode.TooManyRequests ||
                            response.StatusCode == HttpStatusCode.InsufficientStorage)
                        {
                            notes.Add($"{name}: not now (HTTP {(int)response.StatusCode})");
                            return Outcome.Later;
                        }
                    }
                    catch (Exception exception) when (Passing(exception) || exception is Newtonsoft.Json.JsonException)
                    {
                        if (failures == 0) notes.Add($"{name}: {exception.Message}");
                    }
                    if (failures == WaitSeconds.Length) return Outcome.Later;
                    await Task.Delay(TimeSpan.FromSeconds(WaitSeconds[failures++]));
                    // Ask again how much arrived before going on.
                    length = 0;
                }
            }
        }

        private Task<HttpResponseMessage> CallAsync(HttpMethod method, string path, HttpContent? content)
        {
            var request = new HttpRequestMessage(method, new Uri((server.Pin?.Secure(server.Address) ?? server.Address).AbsoluteUri.TrimEnd('/') + "/api/" + path)) { Content = content };
            request.Headers.TryAddWithoutValidation("User-Agent", "c3-launcher");
            if (server.Token.Length != 0) request.Headers.TryAddWithoutValidation(TokenHeader, server.Token);
            return http.SendAsync(request);
        }

        private static bool Passing(Exception exception) => exception is HttpRequestException or OperationCanceledException or IOException;

        public void Dispose() => http.Dispose();
    }
}
