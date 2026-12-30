// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace C3Launcher
{
    // Why an update did not happen, in the player's words.
    internal sealed class C3UpdateException : Exception
    {
        internal C3UpdateException(string message, Exception? cause = null) : base(message, cause)
        {
        }
    }

    // One file of a build: its path under the launcher's folder with forward
    // slashes, and what the coordinator keeps it as, gzipped and named after
    // the hash of the packed bytes.
    internal sealed record C3UpdateFile(string Path, string Sha256, long Size, string PackedSha256, long PackedSize);

    // The complete list of a build's files, signed by whoever makes the
    // builds. The coordinator only carries it: it holds no signing key, so
    // neither it nor the network between can change what a player installs.
    // The same signed bytes lie in the game folder and name the build that is
    // installed; a build without them (one never packed for players) is not
    // updated.
    internal sealed class C3UpdateManifest
    {
        internal const string LauncherFile = "C3.exe";
        internal const string PlayerFile = "game/C3Game.exe";
        internal const string InstalledFile = "game/c3.version.json";
        internal const int MaximumBytes = 4 << 20;
        private const string Product = "c3-update-1";
        private const int MaximumFiles = 20_000;
        private const long MaximumSize = 8L << 30;

        private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private C3UpdateManifest(byte[] signed, long version, IReadOnlyList<C3UpdateFile> files)
        {
            Signed = signed;
            Version = version;
            Files = files;
        }

        // The bytes the server sent, which go to InstalledFile.
        internal byte[] Signed { get; }

        // When the build was packed, as yyyyMMddHHmmss in UTC: a later build is larger.
        internal long Version { get; }
        internal IReadOnlyList<C3UpdateFile> Files { get; }

        // Checks the signature over the exact bytes of the list before reading
        // anything in it. publicKey is an ECDSA P-256 SubjectPublicKeyInfo.
        internal static C3UpdateManifest Open(byte[] signed, byte[] publicKey)
        {
            try
            {
                if (signed.Length > MaximumBytes) throw new InvalidDataException("the list is too large");
                JObject envelope = JObject.Parse(Encoding.UTF8.GetString(signed));
                byte[] list = Convert.FromBase64String(Text(envelope, "manifest"));
                byte[] signature = Convert.FromBase64String(Text(envelope, "signature"));
                using (ECDsa key = ECDsa.Create())
                {
                    key.ImportSubjectPublicKeyInfo(publicKey, out _);
                    if (!key.VerifyData(list, signature, HashAlgorithmName.SHA256)) throw new InvalidDataException("the signature is wrong");
                }
                return Read(signed, JObject.Parse(Encoding.UTF8.GetString(list)));
            }
            catch (Exception exception) when (exception is Newtonsoft.Json.JsonException or FormatException or InvalidDataException or
                                                  CryptographicException or OverflowException or InvalidCastException)
            {
                throw new C3UpdateException(C3LauncherTexts.UpdateNotTrusted, exception);
            }
        }

        private static C3UpdateManifest Read(byte[] signed, JObject list)
        {
            if (Text(list, "product") != Product) throw new InvalidDataException("not a list of this kind");
            long version = Number(list, "version");
            if (version <= 0) throw new InvalidDataException("no version");
            if (list["files"] is not JArray entries || entries.Count is 0 or > MaximumFiles) throw new InvalidDataException("no files");
            var files = new List<C3UpdateFile>(entries.Count);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (JToken entry in entries)
            {
                if (entry is not JObject file) throw new InvalidDataException("not a file");
                var found = new C3UpdateFile(Text(file, "path"), Hash(file, "sha256"), Number(file, "size"),
                    Hash(file, "packedSha256"), Number(file, "packedSize"));
                if (!Allowed(found.Path) || !paths.Add(found.Path)) throw new InvalidDataException($"the path {found.Path}");
                // Nothing packs to nothing.
                if (found.Size < 0 || found.PackedSize < 0 || found.PackedSize == 0 != (found.Size == 0) || (total = checked(total + found.Size + found.PackedSize)) > MaximumSize)
                    throw new InvalidDataException($"the size of {found.Path}");
                files.Add(found);
            }
            if (!paths.Contains(LauncherFile) || !paths.Contains(PlayerFile)) throw new InvalidDataException("a game without its programs");
            return new C3UpdateManifest(signed, version, files);
        }

        // What an update may write: the launcher, the texts beside it and the
        // game folder. The player's own files (c3.json, c3.default.json with
        // the server's address and what they chose there) are never among them.
        internal static bool Allowed(string path)
        {
            string[] parts = path.Split('/');
            if (path.Length > 200 || !parts.All(AllowedName)) return false;
            if (parts.Length == 1) return path == LauncherFile || path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
            return parts[0] == "game" && !string.Equals(path, InstalledFile, StringComparison.OrdinalIgnoreCase);
        }

        private static bool AllowedName(string name) =>
            name.Length != 0 && name[^1] is not ('.' or ' ') && name[0] != ' ' &&
            !name.Any(letter => char.IsControl(letter) || letter is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|') &&
            !Devices.Contains(name.Split('.')[0].TrimEnd());

        private static string Text(JObject json, string key) =>
            json[key] is { Type: JTokenType.String } value ? (string)value! : throw new InvalidDataException($"no {key}");

        private static long Number(JObject json, string key) =>
            json[key] is { Type: JTokenType.Integer } value ? value.Value<long>() : throw new InvalidDataException($"no {key}");

        private static string Hash(JObject json, string key)
        {
            string text = Text(json, key);
            return text.Length == 64 && text.All(char.IsAsciiHexDigitLower) ? text : throw new InvalidDataException($"no {key}");
        }

        public override string ToString() => Version.ToString(CultureInfo.InvariantCulture);
    }
}
