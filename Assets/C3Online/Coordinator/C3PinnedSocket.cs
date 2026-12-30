// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;

namespace C3Lobby
{
    // Opens a WebSocket by TLS to the coordinator this build was released for,
    // which only its certificate's hash vouches for (C3ServerPin). Mono's
    // ClientWebSocket never asks its certificate callback, so the connection
    // and the upgrade (RFC 6455, 4.1) are made here.
    internal static class C3PinnedSocket
    {
        private const string Magic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int MaximumAnswer = 16 * 1024;

        public static async Task<WebSocket> ConnectAsync(Uri uri, C3ServerPin pin, string coordinatorToken, CancellationToken cancellationToken)
        {
            // Unity gives its version on the caller's thread alone.
            string agent = C3CoordinatorApi.UserAgent;
            var tcp = new TcpClient { NoDelay = true };
            // Neither the connect nor Mono's handshake takes a token: closing ends both.
            using CancellationTokenRegistration stop = cancellationToken.Register(tcp.Dispose);
            try
            {
                await tcp.ConnectAsync(uri.Host, uri.Port);
                var stream = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) => pin.Trusts(certificate?.GetRawCertData()));
                await stream.AuthenticateAsClientAsync(uri.Host);
                await UpgradeAsync(stream, uri, agent, coordinatorToken, cancellationToken);
                return WebSocket.CreateFromStream(stream, isServer: false, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
            }
            catch (Exception exception)
            {
                tcp.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                if (exception is WebSocketException) throw;
                throw new WebSocketException(WebSocketError.Faulted, exception);
            }
        }

        private static async Task UpgradeAsync(Stream stream, Uri uri, string agent, string coordinatorToken, CancellationToken cancellationToken)
        {
            byte[] nonce = new byte[16];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create()) random.GetBytes(nonce);
            string key = Convert.ToBase64String(nonce);
            var request = new StringBuilder();
            void Line(string text)
            {
                // A header's value cannot begin another one.
                if (text.IndexOfAny(new[] { '\r', '\n' }) >= 0) throw new WebSocketException("Invalid coordinator request headers; check coordinatorToken.");
                request.Append(text).Append("\r\n");
            }
            Line($"GET {uri.PathAndQuery} HTTP/1.1");
            Line($"Host: {uri.Authority}");
            Line("Connection: Upgrade");
            Line("Upgrade: websocket");
            Line("Sec-WebSocket-Version: 13");
            Line($"Sec-WebSocket-Key: {key}");
            Line($"User-Agent: {agent}");
            if (coordinatorToken.Length != 0) Line($"{C3CoordinatorApi.TokenHeader}: {coordinatorToken}");
            Line(string.Empty);
            byte[] bytes = Encoding.UTF8.GetBytes(request.ToString());
            await stream.WriteAsync(bytes, 0, bytes.Length, cancellationToken);
            await stream.FlushAsync(cancellationToken);

            // Byte by byte: what follows the answer is the socket's already.
            var answer = new StringBuilder();
            byte[] one = new byte[1];
            while (answer.Length < 4 || answer.ToString(answer.Length - 4, 4) != "\r\n\r\n")
            {
                if (answer.Length == MaximumAnswer || await stream.ReadAsync(one, 0, 1, cancellationToken) == 0)
                    throw new WebSocketException("The coordinator did not answer the room socket's request.");
                answer.Append((char)one[0]);
            }
            string[] lines = answer.ToString().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (!lines[0].StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
                throw new WebSocketException($"The coordinator refused the room socket: {lines[0]}");
            using SHA1 sha = SHA1.Create();
            string expected = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + Magic)));
            foreach (string line in lines)
            {
                int colon = line.IndexOf(':');
                if (colon > 0 && line.Substring(0, colon).Equals("Sec-WebSocket-Accept", StringComparison.OrdinalIgnoreCase) &&
                    line.Substring(colon + 1).Trim() == expected) return;
            }
            throw new WebSocketException("The coordinator's answer to the room socket's request is not its own.");
        }
    }
}
