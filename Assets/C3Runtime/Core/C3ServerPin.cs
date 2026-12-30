// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Security.Cryptography;

#nullable enable

namespace C3Runtime
{
    // The coordinator this build was released for, and the hash of the
    // certificate it answers TLS with (Coordinator/Encryption.cs). Its address
    // stays the http:// one players' files name; whatever goes there goes
    // encrypted, to that certificate alone. The release script writes the
    // file (Build/Server/publish.ps1); without it nothing changes. The
    // launcher shares this source.
    public sealed class C3ServerPin
    {
        public const string FileName = "c3-server.txt";
        private readonly string host;
        private readonly int port;
        private readonly byte[] sha256;

        private C3ServerPin(string host, int port, byte[] sha256)
        {
            this.host = host;
            this.port = port;
            this.sha256 = sha256;
        }

        public override string ToString() => $"{host}:{port}";

        // The file's one line: host:port and the hash. Null without one.
        public static C3ServerPin? Read(string file)
        {
            try
            {
                return File.Exists(file) ? Parse(File.ReadAllText(file)) : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        internal static C3ServerPin? Parse(string text)
        {
            string[] parts = text.Trim().Split(' ');
            if (parts.Length != 2 || parts[1].Length != 64) return null;
            int colon = parts[0].LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(parts[0].Substring(colon + 1), out int port) || port is < 1 or > 65535) return null;
            byte[] hash = new byte[32];
            for (int index = 0; index < hash.Length; index++)
                if (!byte.TryParse(parts[1].Substring(index * 2, 2), System.Globalization.NumberStyles.AllowHexSpecifier,
                        System.Globalization.CultureInfo.InvariantCulture, out hash[index])) return null;
            return new C3ServerPin(parts[0].Substring(0, colon), port, hash);
        }

        public bool Names(Uri address) => address.Port == port && string.Equals(address.Host, host, StringComparison.OrdinalIgnoreCase);

        // The address to really connect to.
        public Uri Secure(Uri address) => address.Scheme == Uri.UriSchemeHttp && Names(address)
            ? new UriBuilder(address) { Scheme = Uri.UriSchemeHttps, Port = port }.Uri
            : address;

        // Whether this is the coordinator's own certificate, given as its raw bytes.
        public bool Trusts(byte[]? certificate)
        {
            if (certificate == null) return false;
            using SHA256 algorithm = SHA256.Create();
            byte[] hash = algorithm.ComputeHash(certificate);
            int different = 0;
            for (int index = 0; index < hash.Length; index++) different |= hash[index] ^ sha256[index];
            return different == 0;
        }
    }
}
