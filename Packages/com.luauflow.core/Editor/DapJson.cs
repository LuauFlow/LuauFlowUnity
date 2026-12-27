// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace LuauFlow.Unity.Core.Editor
{
    // DAP distinguishes an omitted field from false/zero and carries arbitrary
    // Luau strings (including embedded NULs). Keep those distinctions without a
    // project dependency on a particular Unity JSON package.
    internal sealed class DapJson : Dictionary<string, object>
    {
        private const int Limit = 1024 * 1024;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        internal T Get<T>(string name, T fallback = default)
        {
            if (!TryGetValue(name, out var value)) return fallback;
            if (value is T typed) return typed;
            throw new FormatException("Invalid DAP field " + name);
        }

        internal static DapJson Parse(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > Limit) throw new FormatException("Invalid DAP payload");
            var reader = new Reader(text);
            if (!(reader.Value(0) is DapJson result) || !reader.End) throw new FormatException("Expected a DAP object");
            return result;
        }

        private sealed class Reader
        {
            private readonly string _text;
            private int _index, _nodes;
            internal Reader(string text) => _text = text;
            private char Current => _index < _text.Length ? _text[_index] : '\0';
            private static FormatException Invalid() => new FormatException("Malformed or oversized DAP JSON");
            private void Skip()
            {
                while (Current is ' ' or '\t' or '\r' or '\n') ++_index;
            }
            internal bool End { get { Skip(); return _index == _text.Length; } }
            private bool Take(char c)
            {
                if (Current != c) return false;
                ++_index;
                return true;
            }
            private void Expect(char c) { if (!Take(c)) throw Invalid(); }

            internal object Value(int depth)
            {
                if (++_nodes > 65536 || depth > 32) throw Invalid();
                Skip();
                if (Take('{'))
                {
                    var obj = new DapJson();
                    Skip();
                    if (!Take('}'))
                    {
                        do
                        {
                            Skip();
                            string key = ReadString();
                            Skip();
                            Expect(':');
                            if (obj.ContainsKey(key)) throw Invalid();
                            obj.Add(key, Value(depth + 1));
                            Skip();
                        } while (Take(','));
                        Expect('}');
                    }
                    return obj;
                }
                if (Take('['))
                {
                    var array = new List<object>();
                    Skip();
                    if (!Take(']'))
                    {
                        do { array.Add(Value(depth + 1)); Skip(); } while (Take(','));
                        Expect(']');
                    }
                    return array;
                }
                if (Current == '"') return ReadString();
                if (Current == 't') { Literal("true"); return true; }
                if (Current == 'f') { Literal("false"); return false; }
                if (Current == 'n') { Literal("null"); return null; }
                // DAP fields we consume are int32. Ignore other valid numeric
                // values in client-specific options without coercing them to ids.
                int start = _index;
                Take('-');
                if (!Take('0')) Digits();
                if (Take('.')) Digits();
                if (Take('e') || Take('E'))
                {
                    if (!Take('-')) Take('+');
                    Digits();
                }
                string digits = _text.Substring(start, _index - start);
                if (int.TryParse(digits, NumberStyles.AllowLeadingSign, Invariant, out int number)) return number;
                if (uint.TryParse(digits, NumberStyles.None, Invariant, out uint unsigned)) return unsigned;
                return null;
            }

            private void Literal(string text) { foreach (char c in text) Expect(c); }
            private void Digits()
            {
                int start = _index;
                while (Current >= '0' && Current <= '9') ++_index;
                if (_index == start) throw Invalid();
            }
            private string ReadString()
            {
                Expect('"');
                var value = new StringBuilder();
                while (!Take('"'))
                {
                    if (Current < ' ') throw Invalid();
                    if (!Take('\\')) { value.Append(_text[_index++]); continue; }
                    if (Take('u'))
                    {
                        if (_text.Length - _index < 4 || !ushort.TryParse(_text.Substring(_index, 4),
                            NumberStyles.AllowHexSpecifier, Invariant, out var code)) throw Invalid();
                        value.Append((char)code);
                        _index += 4;
                    }
                    else
                    {
                        int escape = "\"\\/bfnrt".IndexOf(Current);
                        if (escape < 0) throw Invalid();
                        value.Append("\"\\/\b\f\n\r\t"[escape]);
                        ++_index;
                    }
                }
                return value.ToString();
            }
        }

        internal string Encode()
        {
            var output = new StringBuilder();
            Write(output, this);
            string json = output.ToString();
            if (Encoding.UTF8.GetByteCount(json) > Limit) throw TooLarge();
            return json;
        }

        private static InvalidOperationException TooLarge() =>
            new InvalidOperationException("DAP response exceeds 1 MiB. Request a smaller page.");

        private static void Write(StringBuilder output, object value)
        {
            if (value is string text)
            {
                if (text.Length > Limit - output.Length) throw TooLarge();
                output.Append('"');
                foreach (char c in text)
                {
                    if (c == '"' || c == '\\') output.Append('\\').Append(c);
                    else if (c < ' ' || char.IsSurrogate(c)) output.Append("\\u").Append(((int)c).ToString("x4", Invariant));
                    else output.Append(c);
                }
                output.Append('"');
            }
            else if (value is DapJson obj)
            {
                output.Append('{');
                bool comma = false;
                foreach (var field in obj)
                {
                    if (comma) output.Append(',');
                    comma = true;
                    Write(output, field.Key);
                    output.Append(':');
                    Write(output, field.Value);
                }
                output.Append('}');
            }
            else if (value is IEnumerable<DapJson> array)
            {
                output.Append('[');
                bool comma = false;
                foreach (var item in array)
                {
                    if (comma) output.Append(',');
                    comma = true;
                    Write(output, item);
                }
                output.Append(']');
            }
            else if (value is int number) output.Append(number.ToString(Invariant));
            else if (value is bool flag) output.Append(flag ? "true" : "false");
            else throw new InvalidOperationException("Unsupported DAP response field");
            if (output.Length > Limit) throw TooLarge();
        }
    }
}
