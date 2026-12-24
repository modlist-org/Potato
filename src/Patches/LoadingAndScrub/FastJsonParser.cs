using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Potato;

public static unsafe class FastJsonParser
{
    private static readonly object[] SmallInts = new object[1024 + 360 + 1];
    private static readonly object[] Angles = new object[49];
    private static readonly object Midspin = 999f, True = true, False = false;

    static FastJsonParser()
    {
        for (int i = 0; i < SmallInts.Length; i++) SmallInts[i] = i - 360;
        for (int i = 0; i < Angles.Length; i++) Angles[i] = (i - 24) * 15f;
    }

    public static object Parse(string json) => Parse(json, true);
    public static object Parse(string json, bool poolKeys) => Read(json, null, poolKeys);
    public static object ParsePartially(string json, string upToSection) => Read(json, upToSection, false);

    private static object Read(string json, string section, bool poolKeys)
    {
        if (json == null) return null;
        fixed (char* start = json)
        {
            var reader = new Reader(start, json.Length, section, poolKeys);
            return reader.Read();
        }
    }

    // Reuse only the location in the same immutable string. Never retain a chart or return a shared map.
    [ThreadStatic] private static WeakReference<string> indexedChart;
    [ThreadStatic] private static int settingsOffset;

    public static Dictionary<string, object> ParseSettingsOnly(string json)
    {
        if (json == null) return null;
        fixed (char* start = json)
        {
            var reader = new Reader(start, json.Length, null, false);
            if (indexedChart != null && indexedChart.TryGetTarget(out var chart) && ReferenceEquals(chart, json)
                && (uint)settingsOffset < json.Length && json[settingsOffset] == '{')
                return reader.SettingsAt(start + settingsOffset);
            var settings = reader.Settings(out var location);
            if (settings != null && json.Length >= 65536)
            {
                if (indexedChart == null) indexedChart = new WeakReference<string>(json);
                else indexedChart.SetTarget(json);
                settingsOffset = (int)(location - start);
            }
            return settings;
        }
    }

    private enum Token { Object, EndObject, Array, EndArray, Colon, Comma, String, Number, True, False, Null }

    private ref struct Reader
    {
        private char* pos;
        private readonly char* end;
        private readonly string section;
        private readonly string[] pool;
        private StringBuilder buffer;
        private object[] decimals;

        internal Reader(char* start, int length, string section, bool poolKeys)
        {
            end = start + length;
            pos = length != 0 && *start == '\ufeff' ? start + 1 : start;
            this.section = section;
            pool = poolKeys ? new string[length < 65536 ? 256 : 1024] : null;
            buffer = null;
            decimals = null;
        }

        internal object Read()
        {
            var result = Value(Next(), 0);
            RequireEnd();
            return result;
        }

        private void RequireEnd()
        {
            if (Space(pos) != end) throw new FormatException("Trailing JSON content");
        }

        internal Dictionary<string, object> SettingsAt(char* location)
        {
            pos = location;
            return Object(1);
        }

        internal Dictionary<string, object> Settings(out char* location)
        {
            location = null;
            if (Next() != Token.Object) return null;
            pos++;
            Dictionary<string, object> settings = null;
            // The last top-level settings wins, even after actions or decorations.
            while (true)
            {
                var token = Next();
                if (token == Token.EndObject) { RequireEnd(); return settings; }
                if (token == Token.Comma) continue;
                if (token != Token.String) return null;
                bool wanted = String(true) == "settings";
                if (Next() != Token.Colon) return null;
                pos++;
                token = Next();
                if (wanted)
                {
                    location = pos;
                    settings = Value(token, 1) as Dictionary<string, object>;
                }
                else Skip(token);
            }
        }

        private void Skip(Token token)
        {
            if (token == Token.Number) { Number(); return; }
            if (token == Token.String) { pos++; SkipString(); return; }
            if (token is Token.True or Token.False or Token.Null) return;
            if (token != Token.Array && token != Token.Object) throw new FormatException("Expected JSON value");
            char* closes = stackalloc char[512];
            int depth = 0;
            char* p = pos;
            while (p < end)
            {
                char c = *p++;
                if (c == '"')
                {
                    while (p < end && *p != '"' && *p != '\\') p++;
                    if (p == end) break;
                    if (*p == '"') { p++; continue; }
                    pos = p;
                    SkipString();
                    p = pos;
                }
                else if (c == '[' || c == '{')
                {
                    if (depth == 512) throw new FormatException("JSON nesting limit");
                    closes[depth++] = c == '[' ? ']' : '}';
                }
                else if (c == ']' || c == '}')
                {
                    if (closes[--depth] != c) throw new FormatException("Mismatched JSON delimiter");
                    if (depth == 0) { pos = p; return; }
                }
            }
            throw new OverflowException();
        }

        private void SkipString()
        {
            while (pos < end)
            {
                char c = *pos++;
                if (c == '"') return;
                if (c == '\\' && pos < end && *pos++ == 'u') Unicode();
            }
            throw new OverflowException();
        }

        private Token Next()
        {
            pos = Space(pos);
            if (pos == end) throw new FormatException("Unexpected end of JSON");
            switch (*pos)
            {
                case '{': return Token.Object;
                case '}': pos++; return Token.EndObject;
                case '[': return Token.Array;
                case ']': pos++; return Token.EndArray;
                case ':': return Token.Colon;
                case ',': pos++; return Token.Comma;
                case '"': return Token.String;
                case '-' or >= '0' and <= '9': return Token.Number;
            }
            char* start = pos;
            Word();
            return (pos - start) switch
            {
                4 when Equal(start, "true") => Token.True,
                4 when Equal(start, "null") => Token.Null,
                5 when Equal(start, "false") => Token.False,
                _ => throw new FormatException("Invalid JSON literal")
            };
        }

        // BOM is whitespace between tokens but not a word delimiter.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Delimiter(char c) => c is ',' or ']' or '}' or ' ' or '\t' or '\n' or '\r' or '{' or '[' or ':' or '"';

        private void Word()
        {
            char* p = pos;
            while (p < end && !Delimiter(*p)) p++;
            pos = p;
        }

        private object Value(Token token, int depth)
        {
            if (depth > 512) throw new FormatException("JSON nesting limit");
            switch (token)
            {
                case Token.Object: return Object(depth);
                case Token.Array: return Array(depth);
                case Token.String: return String(false);
                case Token.Number: return Number();
                case Token.True: return True;
                case Token.False: return False;
                case Token.Null: return null;
                default: throw new FormatException("Expected JSON value");
            }
        }

        private Dictionary<string, object> Object(int depth)
        {
            pos++;
            var map = new Dictionary<string, object>(7);
            while (true)
            {
                if (pos < end && *pos == ',') pos++;
                if (pos == end || *pos != '"')
                {
                    var token = Next();
                    if (token == Token.EndObject) return map;
                    if (token == Token.Comma) continue;
                    if (token != Token.String) throw new FormatException("Expected JSON key");
                }
                string key = String(true);
                if ((pos == end || *pos != ':') && Next() != Token.Colon) throw new FormatException("Expected ':'");
                if (depth == 0 && section != null && key == section)
                {
                    pos = end; // The requested prefix ends before this value.
                    return map;
                }
                pos++;
                object value;
                if (pos < end && depth < 512 && *pos == '"') value = String(false);
                else if (pos < end && depth < 512 && (uint)(*pos - '0') <= 9) value = Number();
                else
                {
                    var item = Next();
                    value = item == Token.Array && depth < 512 && key.Length == 9 && key == "angleData"
                        ? Array(depth + 1, AngleCapacity()) : Value(item, depth + 1);
                }
                map[key] = value;
            }
        }

        private int AngleCapacity()
        {
            int count = 1;
            for (char* p = pos + 1; p < end; p++)
            {
                if (*p == ',') count++;
                else if (*p is ']' or '[' or '{' or '}' or '"') break;
            }
            return count;
        }

        private List<object> Array(int depth, int capacity = 2)
        {
            pos++;
            if (pos < end && *pos == ']') { pos++; return new List<object>(); }
            var list = new List<object>(capacity);
            while (true)
            {
                if (pos < end && *pos == ',') pos++;
                if (pos < end && (uint)(*pos - '0') <= 9 && depth < 512)
                {
                    list.Add(Number());
                    continue;
                }
                var item = Next();
                if (item == Token.EndArray) return list;
                if (item == Token.Object && depth < 511 && pool != null && section == null &&
                    TryTwirl(out int floor))
                {
                    list.Add(new Dictionary<string, object>(2) { ["floor"] = Integer(floor), ["eventType"] = "Twirl" });
                    PotatoStats.PooledKeys += 2;
                    continue;
                }
                if (item != Token.Comma) list.Add(Value(item, depth + 1));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private char* Space(char* p)
        {
            while (p < end && *p is ' ' or '\t' or '\r' or '\n' or '\ufeff') p++;
            return p;
        }

        // Commit only after the closing brace. Additional fields, duplicate keys,
        // non-integer floors and partial reads all use the regular object parser.
        private bool TryTwirl(out int floor)
        {
            floor = 0;
            char* p = Space(pos + 1);
            if (end - p < 32 || !Equal(p, "\"floor\"")) return false;
            p = Space(p + 7);
            if (p == end || *p != ':') return false;
            p = Space(p + 1);
            char* digits = p;
            while (p < end && (uint)(*p - '0') <= 9)
                floor = unchecked(floor * 10 + *p++ - '0');
            if ((uint)(p - digits - 1) >= 9 || p - digits > 1 && *digits == '0') return false;
            p = Space(p);
            if (p == end || *p != ',') return false;
            p = Space(p + 1);
            if (end - p < 11 || !Equal(p, "\"eventType\"")) return false;
            p = Space(p + 11);
            if (p == end || *p != ':') return false;
            p = Space(p + 1);
            if (end - p < 7 || !Equal(p, "\"Twirl\"")) return false;
            p = Space(p + 7);
            if (p == end || *p != '}') return false;
            pos = p + 1;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object Integer(int n) => (uint)(n + 360) < SmallInts.Length ? SmallInts[n + 360] : n;

        private object Number()
        {
            char* p = pos;
            bool negative = *p == '-';
            if (negative && (++p == end || (uint)(*p - '0') > 9)) return SlowNumber();
            char* digits = p;
            int n = *p++ - '0';
            while (p < end && (uint)(*p - '0') <= 9)
                n = unchecked(n * 10 + (*p++ - '0'));
            if (p - digits > 9 || p - digits > 1 && *digits == '0') return SlowNumber();
            if (p == end || *p is ',' or ']' or '}' || Delimiter(*p))
            {
                pos = p;
                return Integer(negative ? -n : n);
            }
            if (*p != '.') return SlowNumber();
            char* fraction = ++p;
            int scale = 1;
            while (p < end && (uint)(*p - '0') <= 9)
            {
                // Seven decimal digits and the divisor are exactly representable in binary32.
                if (p - digits > 7) return SlowNumber();
                n = n * 10 + (*p++ - '0');
                scale *= 10;
            }
            if (p == fraction || (negative && n == 0) || (p < end && !Delimiter(*p))) return SlowNumber();
            pos = p;
            return BoxFloat((negative ? -n : n) / (float)scale);
        }

        private object SlowNumber()
        {
            char* start = pos;
            Word();
            var word = new ReadOnlySpan<char>(start, (int)(pos - start));
            // TryParse alone permits leading zeroes, missing fraction digits and trailing NULs.
            int first = word[0] == '-' ? 1 : 0;
            if (first == word.Length || (uint)(word[first] - '0') > 9 ||
                (uint)(word[word.Length - 1] - '0') > 9 ||
                word[first] == '0' && word.Length > first + 1 && (uint)(word[first + 1] - '0') <= 9)
                throw new FormatException("Invalid JSON number");
            int marker = word.IndexOfAny('.', 'e', 'E');
            if (marker < 0)
            {
                if (!int.TryParse(word, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int integer))
                    throw new FormatException("Invalid JSON integer");
                return Integer(integer);
            }
            if (word[marker] == '.' && (uint)(word[marker + 1] - '0') > 9 ||
                !float.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                !float.IsFinite(value))
                throw new FormatException("Invalid JSON number");
            return value;
        }

        private object BoxFloat(float value)
        {
            if (value == 999f) return Midspin;
            int angle = (int)value;
            if (angle == value && (uint)(angle + 360) <= 720 && angle % 15 == 0) return Angles[angle / 15 + 24];
            decimals ??= new object[64];
            ref object slot = ref decimals[(int)(value * 4) & 63];
            if (slot != null && (float)slot == value) return slot;
            return slot = value;
        }

        private string String(bool key)
        {
            if (pos < end) pos++;
            char* start = pos;
            int index = -1;
            if (pool != null && end - start >= 2)
            {
                int mask = pool.Length - 1;
                int hash = start[0] * 131 + start[1];
                // Match the closing quote as well, so a hit needs only one pass over the text.
                for (int i = 0; i < 8; i++)
                {
                    int at = (hash + i) & mask;
                    string slot = pool[at];
                    if (slot == null) { index = at; break; }
                    int len = slot.Length;
                    if (end - start > len && start[len] == '"' && Equal(start, slot))
                    {
                        pos = start + len + 1;
                        if (key) PotatoStats.PooledKeys++;
                        return slot;
                    }
                }
            }
            char* p = pos;
            while (p < end && *p >= ' ' && *p != '"' && *p != '\\') p++;
            if (p < end && *p == '\\') return Escaped(start, p);
            if (p == end || *p != '"') throw new FormatException("Invalid JSON string");
            pos = p + 1;
            int length = (int)(p - start);
            string result = new string(start, 0, length);
            if (index >= 0 && length <= 128) pool[index] = result;
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Equal(char* start, string value)
        {
            fixed (char* other = value)
                for (int i = 0; i < value.Length; i++)
                    if (start[i] != other[i]) return false;
            return true;
        }

        private string Escaped(char* start, char* p)
        {
            (buffer ??= new StringBuilder()).Clear();
            pos = p;
            while (pos < end)
            {
                char c = *pos++;
                if (c < ' ') throw new FormatException("Control character in JSON string");
                if (c != '"' && c != '\\') continue;
                buffer.Append(start, (int)(pos - start - 1));
                if (c == '"') return buffer.ToString();
                if (pos == end) break;
                char escape = *pos++;
                switch (escape)
                {
                    case '"' or '/' or '\\': buffer.Append(escape); break;
                    case 'b': buffer.Append('\b'); break;
                    case 'f': buffer.Append('\f'); break;
                    case 'n': buffer.Append('\n'); break;
                    case 'r': buffer.Append('\r'); break;
                    case 't': buffer.Append('\t'); break;
                    case 'u': buffer.Append(Unicode()); break;
                    default: throw new FormatException("Invalid JSON escape");
                }
                start = pos;
            }
            throw new FormatException("Unterminated JSON string");
        }

        private char Unicode()
        {
            if (end - pos < 4) throw new FormatException("Short Unicode escape");
            int code = 0;
            for (int i = 0; i < 4; i++)
            {
                int digit = HexColorFastParser.Digit(pos[i]);
                if (digit < 0) throw new FormatException("Invalid Unicode escape");
                code = code * 16 + digit;
            }
            pos += 4;
            return (char)code;
        }
    }
}
