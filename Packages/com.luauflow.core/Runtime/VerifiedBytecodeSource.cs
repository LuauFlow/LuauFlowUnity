// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LuauFlow.Runtime;

namespace LuauFlow.Unity.Core
{
    internal sealed class VerifiedBytecodeSource : ILuauFlowScriptSourceEx
    {
        private const string Manifest = "manifest.json";
        private const string NativeManifest = "@luauflow-gen/deterministic_verified.manifest";
        private readonly string _directory;
        private readonly Dictionary<string, Entry> _files = new(StringComparer.Ordinal);

        private readonly struct Entry
        {
            internal readonly int Size;
            internal readonly byte[] Digest;
            internal Entry(int size, byte[] digest) { Size = size; Digest = digest; }
        }

        internal VerifiedBytecodeSource(string directory, bool deterministic, string manifestSha256)
        {
            _directory = Path.GetFullPath(directory);
            var expected = DecodeHash(Manifest, manifestSha256);
            var json = ReadBytes(Manifest);
            using var sha = SHA256.Create();
            if (!sha.ComputeHash(json).AsSpan().SequenceEqual(expected))
                throw Invalid(Manifest, "SHA-256 mismatch");
            new Reader(json).Parse(_files, deterministic);

            // Check even modules not required by this entry point. Keep only the
            // index, never cache the bytes or trust a subsequent read by path.
            foreach (var item in _files)
            {
                using var stream = Open(item.Key, item.Value.Size);
                if (!sha.ComputeHash(stream).AsSpan().SequenceEqual(item.Value.Digest))
                    throw Invalid(item.Key, "SHA-256 mismatch");
            }
        }

        public bool TryRead(string virtualPath, out byte[] utf8Source)
        {
            utf8Source = Array.Empty<byte>();
            return false;
        }

        public LfScriptReadResult Read(string virtualPath, out byte[] bytes, out LfScriptFormat format)
        {
            if (!_files.TryGetValue(virtualPath, out var entry))
                throw Invalid(virtualPath, "not listed in " + Manifest);
            format = virtualPath == NativeManifest ? LfScriptFormat.Source : LfScriptFormat.Bytecode;
            bytes = ReadBytes(virtualPath, entry.Size);
            if (!Validate(virtualPath, bytes, format, false))
                throw Invalid(virtualPath, "SHA-256 mismatch");
            return LfScriptReadResult.Found;
        }

        // Invoked again by the host policy on the exact native copy Luau will load.
        internal bool Validate(string path, ReadOnlySpan<byte> data, LfScriptFormat format, bool hotReload)
        {
            if (hotReload || !_files.TryGetValue(path, out var entry) || data.Length != entry.Size ||
                format != (path == NativeManifest ? LfScriptFormat.Source : LfScriptFormat.Bytecode))
                return false;
            using var sha = SHA256.Create();
            Span<byte> digest = stackalloc byte[32];
            return sha.TryComputeHash(data, digest, out var count) && count == digest.Length &&
                digest.SequenceEqual(entry.Digest);
        }

        private static InvalidDataException Invalid(string path, string reason) =>
            new InvalidDataException("LuauFlow bytecode " + path + ": " + reason);

        private FileStream Open(string path, int size)
        {
            // Only the fixed manifest name and canonical, indexed paths reach here.
            var file = Path.Combine(_directory, path == Manifest ? path : path.Substring(1));
            try
            {
                for (string part = file; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
                    if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                        throw Invalid(path, "linked file or directory " + part);
                var stream = File.OpenRead(file);
                if (stream.Length > 0 && stream.Length <= int.MaxValue && (size < 0 || stream.Length == size))
                    return stream;
                stream.Dispose();
                throw Invalid(path, "unexpected file size");
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                throw new InvalidDataException("Cannot read LuauFlow bytecode " + path + " at " + file, error);
            }
        }

        private byte[] ReadBytes(string path, int size = -1)
        {
            using var stream = Open(path, size);
            var bytes = new byte[(int)stream.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int count = stream.Read(bytes, offset, bytes.Length - offset);
                if (count == 0) throw Invalid(path, "truncated file");
                offset += count;
            }
            if (stream.ReadByte() != -1) throw Invalid(path, "file size changed");
            return bytes;
        }

        private static byte[] DecodeHash(string path, string hex)
        {
            const string digits = "0123456789abcdef";
            if (hex == null || hex.Length != 64) throw Invalid(path, "invalid SHA-256 length");
            var bytes = new byte[32];
            for (int i = 0; i < bytes.Length; ++i)
            {
                int hi = digits.IndexOf(hex[2 * i]), lo = digits.IndexOf(hex[2 * i + 1]);
                if (hi < 0 || lo < 0) throw Invalid(path, "expected lowercase SHA-256");
                bytes[i] = (byte)((hi << 4) | lo);
            }
            return bytes;
        }

        private static bool Canonical(string path)
        {
            if (!(path.StartsWith("@game/", StringComparison.Ordinal) ||
                  path.StartsWith("@luauflow/", StringComparison.Ordinal) ||
                  path.StartsWith("@luauflow-gen/", StringComparison.Ordinal)) ||
                !path.EndsWith(".luauc", StringComparison.Ordinal) ||
                path.EndsWith(".d.luauc", StringComparison.OrdinalIgnoreCase)) return false;
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_.-";
            foreach (var part in path.Substring(1, path.Length - 7).Split('/'))
            {
                if (part.Length == 0 || part[part.Length - 1] == '.') return false;
                foreach (var c in part) if (alphabet.IndexOf(c) < 0) return false;
                // The publisher excludes Win32 devices on both platforms.
                var stem = part.Split('.')[0].ToUpperInvariant();
                if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
                    (stem.Length == 4 && char.IsDigit(stem[3]) &&
                     (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))))
                    return false;
            }
            return true;
        }

        // V1 emits only unescaped printable ASCII strings and unsigned integers.
        // Unity's field-based deserializer silently accepts duplicate/unknown keys
        // and supplies default values for missing fields (notably optimization=0).
        private sealed class Reader
        {
            private readonly string _json;
            private int _cursor;
            internal Reader(byte[] json) { _json = Encoding.UTF8.GetString(json); }

            internal void Parse(Dictionary<string, Entry> files, bool deterministic)
            {
                var fields = new HashSet<string>(StringComparer.Ordinal);
                Expect('{');
                do
                {
                    var key = Key(fields);
                    if (key == "modules") { Modules(files, deterministic); continue; }
                    bool valid = key switch
                    {
                        "version" => Number() == 1,
                        "sdkRevision" => Text() == BytecodeIdentity.SdkRevision,
                        "luauCommit" => Text() == BytecodeIdentity.LuauCommit,
                        "compilerSha256" => BytecodeIdentity.KnownCompiler(Text()),
                        "profile" => Text() == (deterministic ? "deterministic" : "ordinary"),
                        "optimization" => Number() == (deterministic ? 0 : 2),
                        "debugLevel" => Number() == 1,
                        _ => false
                    };
                    if (!valid) throw Invalid(Manifest, "unsupported or mismatched field " + key);
                } while (Take(','));
                Expect('}');
                Skip();
                if (fields.Count != 8 || _cursor != _json.Length)
                    throw Invalid(Manifest, "missing field or trailing content");
            }

            private void Modules(Dictionary<string, Entry> files, bool deterministic)
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var fields = new HashSet<string>(StringComparer.Ordinal);
                var native = deterministic ? new StringBuilder() : null;
                string previous = null;
                Expect('[');
                do
                {
                    Expect('{');
                    string path = null, hash = null;
                    int size = 0;
                    fields.Clear();
                    do
                    {
                        var key = Key(fields);
                        switch (key)
                        {
                            case "path": path = Text(); break;
                            case "size": size = Number(); break;
                            case "sha256": hash = Text(); break;
                            default: throw Invalid(Manifest, "unknown module field " + key);
                        }
                    } while (Take(','));
                    Expect('}');
                    if (path == null || !Canonical(path) || size == 0 ||
                        string.CompareOrdinal(previous, path) >= 0 || !paths.Add(path))
                        throw Invalid(Manifest, "invalid, duplicate or unsorted module " + path);
                    files.Add(path, new Entry(size, DecodeHash(path, hash)));
                    native?.Append(path).Append('\t').Append(hash).Append('\n');
                    previous = path;
                } while (Take(','));
                Expect(']');
                if (native != null)
                {
                    // The native manifest must be the exact projection of this same
                    // ordered index, including tab separators and final LF.
                    var bytes = Encoding.ASCII.GetBytes(native.ToString());
                    using var sha = SHA256.Create();
                    files.Add(NativeManifest, new Entry(bytes.Length, sha.ComputeHash(bytes)));
                }
            }

            private void Skip()
            {
                while (_cursor < _json.Length && " \r\n\t".IndexOf(_json[_cursor]) >= 0) ++_cursor;
            }

            private bool Take(char token)
            {
                Skip();
                if (_cursor == _json.Length || _json[_cursor] != token) return false;
                ++_cursor;
                return true;
            }

            private void Expect(char token)
            {
                if (!Take(token)) throw Invalid(Manifest, $"expected '{token}' at {_cursor}");
            }

            private string Key(HashSet<string> fields)
            {
                var key = Text();
                if (!fields.Add(key)) throw Invalid(Manifest, "duplicate field " + key);
                Expect(':');
                return key;
            }

            private string Text()
            {
                Expect('"');
                int start = _cursor;
                while (_cursor < _json.Length && _json[_cursor] != '"')
                {
                    char c = _json[_cursor++];
                    if (c < ' ' || c > '~' || c == '\\') throw Invalid(Manifest, "invalid string");
                }
                if (_cursor == _json.Length) throw Invalid(Manifest, "unterminated string");
                return _json.Substring(start, _cursor++ - start);
            }

            private int Number()
            {
                Skip();
                int start = _cursor, value = 0;
                while (_cursor < _json.Length && _json[_cursor] >= '0' && _json[_cursor] <= '9')
                {
                    int digit = _json[_cursor++] - '0';
                    if (value > (int.MaxValue - digit) / 10) throw Invalid(Manifest, "integer out of range");
                    value = value * 10 + digit;
                }
                if (_cursor == start || (_cursor - start > 1 && _json[start] == '0'))
                    throw Invalid(Manifest, "invalid integer");
                return value;
            }
        }
    }
}
