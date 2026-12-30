using System;
using System.Collections.Generic;
using System.Text;
using ADOFAI;
using UnityEngine;

namespace Potato;

// Builds a LevelEvent straight from its chart row, with the values, order and types that the JSON reader followed by
// LevelEvent.Decode would give. Null means the row has something unusual and needs that route. One reader per thread.
internal sealed unsafe class EventRowReader
{
    private static readonly Dictionary<string, object> noData = new();
    private static readonly Dictionary<string, bool> noSwitches = new();
    private static readonly object yes = true, no = false;
    private static readonly object[] integers = Integers();
    private static readonly byte[][] common = { Bytes("floor"), Bytes("eventType"), Bytes("active"), Bytes("visible"), Bytes("locked"), Bytes("failHitbox") };
    private static readonly byte[] enabledBytes = Bytes("Enabled");
    private static readonly double[] powers = { 1, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15 };

    private sealed class Slot
    {
        internal string Key;
        internal byte[] Name;
        internal PropertyType Type;
        internal Type Enum;
        internal object Default;
        internal bool Required, Flag;
        internal readonly List<(byte[] Text, object Value)> Seen = new();
        internal object Value;
        internal int Row;
    }

    private sealed class Plan
    {
        internal LevelEventInfo Info;
        internal byte[] Name;
        internal Slot[] Slots;
        // Older charts have failHitbox instead of a hitbox kind.
        internal Slot Hitbox;
        internal Slot Tag, Image;
        // Every field at its default and switched off, in slot order. A row copies it and fills in what it has.
        internal LevelEvent Empty;
    }

    private readonly Dictionary<int, Plan> plans = new();
    private readonly object[] floats = new object[4096], vectors = new object[4096];
    private readonly Tuple<int, TileRelativeTo>[] tiles = new Tuple<int, TileRelativeTo>[256];
    private readonly (byte[] Text, object Value)[] strings = new (byte[], object)[1024];
    private byte* at, end;
    private int rowNumber;
    private bool outline;

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static object[] Integers()
    {
        var values = new object[1385];
        for (int i = 0; i < values.Length; i++) values[i] = i - 360;
        return values;
    }

    private static Plan Create(LevelEventType type)
    {
        // These rewrite older fields first.
        if (type is LevelEventType.None or LevelEventType.CustomBackground or LevelEventType.BackgroundSettings or LevelEventType.ScalePlanets ||
            !GCS.levelEventsInfo.TryGetValue(type.ToString(), out var info) || info.GetType() != typeof(LevelEventInfo) ||
            info.type != type || info.name != type.ToString() || !info.taroDLCCheck) return null;
        bool pro = LevelEvent.enableProEvents;
        var slots = new List<Slot>();
        foreach (var pair in info.propertiesInfo)
        {
            var property = pair.Value;
            if (property.pro && !pro || pair.Key == "floor" || !property.encode) continue;
            slots.Add(new Slot { Key = pair.Key, Name = Bytes(pair.Key), Type = property.type, Enum = property.enumType,
                Default = property.value_default, Flag = pair.Key is "active" or "visible" or "locked",
                Required = type == LevelEventType.AddDecoration && pair.Key is "decorationImage" or "parallax" ||
                    type == LevelEventType.AddText && pair.Key == "parallax" });
        }
        var data = new Dictionary<string, object>(slots.Count);
        var disabled = new Dictionary<string, bool>(slots.Count);
        foreach (var slot in slots)
        {
            data.Add(slot.Key, slot.Default);
            disabled.Add(slot.Key, true);
        }
        var empty = new LevelEvent(-1, type, info, data, disabled, true, true, false);
        EventData.Trim(EventData.Data(empty));
        EventData.Trim(empty.disabled);
        return new Plan { Info = info, Name = Bytes(info.name), Slots = slots.ToArray(),
            Hitbox = type == LevelEventType.AddDecoration ? slots.Find(slot => slot.Key == "hitbox") : null,
            Tag = slots.Find(slot => slot.Key == "tag" && slot.Type == PropertyType.String), Image = slots.Find(slot => slot.Key == "decorationImage"),
            Empty = empty };
    }

    // The game's settings decide which fields a type has. Ask now for rows that are read later.
    internal void Prepare(int typeId)
    {
        if (!plans.ContainsKey(typeId)) plans.Add(typeId, Create((LevelEventType)typeId));
    }

    // Checks the whole row like Read, but the result still has the table of an empty event. Only its floor, its switches and
    // its tag are known. Null for a row that sets an image, because the editor loads those at once.
    internal LevelEvent Outline(byte[] row, int typeId, out string tag)
    {
        tag = null;
        Prepare(typeId);
        if (!EventData.Works || plans[typeId] is not { Tag: { } slot } plan) return null;
        outline = true;
        try
        {
            var result = Read(row, typeId);
            if (result == null || plan.Image?.Row == rowNumber) return null;
            tag = (slot.Row == rowNumber ? slot.Value : slot.Default) as string;
            return tag == null ? null : result;
        }
        finally { outline = false; }
    }

    internal LevelEvent Read(byte[] row, int typeId) => Read(row, 0, row.Length, typeId);

    internal LevelEvent Read(byte[] bytes, int offset, int length, int typeId)
    {
        Prepare(typeId);
        var plan = plans[typeId];
        if (plan == null) return null;
        fixed (byte* start = bytes)
        {
            at = start + offset;
            end = at + length;
            return Read(plan);
        }
    }

    private LevelEvent Read(Plan plan)
    {
        var slots = plan.Slots;
        int floor = -1, next = 0, number = ++rowNumber;
        bool active = true, visible = true, locked = false, typed = false, old = false, hit = false;
        Space();
        if (at == end || *at++ != '{') return null;
        while (true)
        {
            while (at < end && (*at == ',' || White(*at))) at++;
            if (at == end) return null;
            if (*at == '}')
            {
                at++;
                Space();
                if (at != end || !typed) return null;
                break;
            }
            if (!Text(out var key)) return null;
            Space();
            if (at == end || *at++ != ':') return null;
            Space();
            if (at == end) return null;
            // "floor" and "eventType" lead every row and are never in slots.
            int klen = key.Length;
            if (klen == 5 && key[0] == 'f' && key.SequenceEqual(common[0]))
            {
                if (!Number(out _, out floor, out bool whole) || !whole) return null;
                continue;
            }
            if (klen == 9 && key[0] == 'e' && key.SequenceEqual(common[1]))
            {
                if (!Text(out var name) || !name.SequenceEqual(plan.Name)) return null;
                typed = true;
                continue;
            }
            // Rows normally keep the order of the game's own table.
            int slot = -1;
            byte k0 = klen != 0 ? key[0] : (byte)0;
            for (int i = 0; i < slots.Length; i++)
            {
                int j = next + i;
                if (j >= slots.Length) j -= slots.Length;
                var nm = slots[j].Name;
                if (nm.Length != klen || klen != 0 && nm[0] != k0 || !key.SequenceEqual(nm)) continue;
                slot = j;
                next = j + 1;
                break;
            }
            int field = 2;
            if (slot < 0 || slots[slot].Flag)
                while (field < common.Length && (common[field].Length != klen || !key.SequenceEqual(common[field]))) field++;
            if (slot >= 0)
            {
                // Outline refuses this row anyway.
                if (outline && slots[slot] == plan.Image) return null;
                byte* value = at;
                if (!Value(slots[slot], plan.Tag, out slots[slot].Value)) return null;
                slots[slot].Row = number;
                if (!slots[slot].Flag) continue;
                // MoveDecorations has a property with the same name as the row's own switch.
                bool text = *value == '"';
                if (field == 2) active = text || *value == 't';
                else if (field == 3) visible = text || *value == 't';
                else if (field == 4) locked = !text && *value == 't';
                continue;
            }
            switch (field)
            {
                case 0:
                    if (!Number(out _, out floor, out bool whole) || !whole) return null;
                    break;
                case 1:
                    if (!Text(out var name) || !name.SequenceEqual(plan.Name)) return null;
                    typed = true;
                    break;
                case 2: if (!Literal(out active)) return null; break;
                case 3: if (!Literal(out visible)) return null; break;
                case 4: if (!Literal(out locked)) return null; break;
                case 5:
                    if (*at == '"')
                    {
                        if (!Text(out var fail)) return null;
                        hit = Enabled(fail);
                    }
                    else if (!Literal(out hit)) return null;
                    old = true;
                    break;
                default:
                    // The game ignores a field that its table lacks.
                    if (*at == '"' ? !Text(out _) : *at == '[' ? !Pair(out _, out _) :
                        *at is (byte)'t' or (byte)'f' ? !Literal(out _) : !Number(out _, out _, out _)) return null;
                    break;
            }
        }
        if (old && plan.Hitbox is { } hitbox && hitbox.Row != number)
        {
            hitbox.Value = hit ? HitboxType.Kill : HitboxType.None;
            hitbox.Row = number;
        }
        foreach (var slot in slots)
            if (slot.Required && slot.Row != number) return null;
        Dictionary<string, object> data;
        Dictionary<string, bool> disabled;
        LevelEvent result;
        if (outline)
        {
            result = EventData.Outline(plan.Empty);
            (result.floor, result.active, result.visible, result.locked) = (floor, active, visible, locked);
            return result;
        }
        if (EventData.Works && slots.Length != 0)
        {
            data = EventData.Clone(EventData.Data(plan.Empty));
            disabled = EventData.Clone(plan.Empty.disabled);
            var values = EventData.Entries(data);
            var switches = EventData.Entries(disabled);
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i].Row != number) continue;
                values[i].Value = slots[i].Value;
                switches[i].Value = false;
            }
            result = EventData.With(plan.Empty, data, disabled);
            (result.floor, result.active, result.visible, result.locked) = (floor, active, visible, locked);
            return result;
        }
        data = new Dictionary<string, object>(slots.Length);
        disabled = new Dictionary<string, bool>(slots.Length);
        foreach (var slot in slots)
        {
            bool present = slot.Row == number;
            disabled.Add(slot.Key, !present);
            data.Add(slot.Key, present ? slot.Value : slot.Default);
        }
        result = new LevelEvent(floor, plan.Info.type, plan.Info, noData, noSwitches, active, visible, locked);
        EventData.Data(result) = data;
        result.disabled = disabled;
        return result;
    }

    private bool Value(Slot slot, Slot tagSlot, out object value)
    {
        value = null;
        float a, b;
        int n;
        bool whole;
        switch (slot.Type)
        {
            case PropertyType.Enum:
                if (!Text(out var name)) return false;
                for (int i = 0, sc = slot.Seen.Count; i < sc; i++)
                {
                    var seen = slot.Seen[i];
                    if (seen.Text.Length == name.Length && name.SequenceEqual(seen.Text)) { value = seen.Value; return true; }
                }
                try { value = Enum.Parse(slot.Enum, Encoding.UTF8.GetString(name)); }
                catch (Exception) { return false; }
                if (slot.Seen.Count < 64) slot.Seen.Add((name.ToArray(), value));
                return true;
            case PropertyType.Bool:
                if (*at != '"')
                {
                    if (!Literal(out bool on)) return false;
                    value = on ? yes : no;
                    return true;
                }
                if (!Text(out var word)) return false;
                value = Enabled(word) ? yes : no;
                return true;
            case PropertyType.Float:
                if (!Number(out a, out _, out _)) return false;
                if (!outline) value = Box(a);
                return true;
            case PropertyType.Int: case PropertyType.Rating:
                if (!Number(out _, out n, out whole) || !whole) return false;
                if (!outline) value = (uint)(n + 360) < integers.Length ? integers[n + 360] : n;
                return true;
            case PropertyType.Vector2:
                if (*at != '[')
                {
                    if (!Number(out a, out _, out _)) return false;
                    if (!outline) value = Box(a, a);
                    return true;
                }
                if (!Pair(out a, out b)) return false;
                if (!outline) value = Box(a, b);
                return true;
            case PropertyType.FloatPair:
                if (!Pair(out a, out b)) return false;
                if (!outline) value = new Tuple<float, float>(a, b);
                return true;
            case PropertyType.Tile:
                if (*at++ != '[') return false;
                Space();
                if (!Number(out _, out n, out whole) || !whole || !Comma() || !Text(out var side)) return false;
                Space();
                if (at == end || *at++ != ']') return false;
                object relative = null;
                for (int i = 0, sc = slot.Seen.Count; i < sc; i++)
                {
                    var seen = slot.Seen[i];
                    if (seen.Text.Length == side.Length && side.SequenceEqual(seen.Text)) { relative = seen.Value; break; }
                }
                if (relative == null)
                {
                    try { relative = Enum.Parse(typeof(TileRelativeTo), Encoding.UTF8.GetString(side)); }
                    catch (Exception) { return false; }
                    slot.Seen.Add((side.ToArray(), relative));
                }
                if (outline) return true;
                ref var tile = ref tiles[(n * 4 + (int)(TileRelativeTo)relative) & 255];
                if (tile == null || tile.Item1 != n || tile.Item2 != (TileRelativeTo)relative) tile = new(n, (TileRelativeTo)relative);
                value = tile;
                return true;
            case PropertyType.String: case PropertyType.LongString: case PropertyType.Color: case PropertyType.File:
                if (!Text(out var text) || slot.Key == "components" && text.Length != 0) return false;
                if (outline && slot != tagSlot) return true;
                if (text.Length == 0) { value = ""; return true; }
                // Most rows repeat or alternate between two recent strings.
                int seenCount = slot.Seen.Count;
                if (seenCount != 0)
                {
                    var s0 = slot.Seen[0];
                    if (s0.Text.Length == text.Length && text.SequenceEqual(s0.Text)) { value = s0.Value; return true; }
                    if (seenCount > 1)
                    {
                        var s1 = slot.Seen[1];
                        if (s1.Text.Length == text.Length && text.SequenceEqual(s1.Text))
                        {
                            slot.Seen[1] = s0; slot.Seen[0] = s1;
                            value = s1.Value; return true;
                        }
                    }
                }
                uint hash = 2166136261;
                foreach (byte c in text) hash = (hash ^ c) * 16777619;
                ref var entry = ref strings[(hash ^ hash >> 16) & 1023];
                if (entry.Text == null || !text.SequenceEqual(entry.Text)) entry = (text.ToArray(), Encoding.UTF8.GetString(text));
                value = entry.Value;
                if (seenCount == 0) slot.Seen.Add(entry);
                else if (seenCount == 1) { slot.Seen.Add(slot.Seen[0]); slot.Seen[0] = entry; }
                else { slot.Seen[1] = slot.Seen[0]; slot.Seen[0] = entry; }
                return true;
            default: return false;
        }
    }

    // Rows repeat the same few values, and nobody can change a boxed one. Compared by bits, for NaN and -0.
    private object Box(float a)
    {
        uint bits = *(uint*)&a;
        ref var known = ref floats[bits * 2654435769 >> 20];
        if (known is float f && *(uint*)&f == bits) return known;
        return known = a;
    }

    private object Box(float a, float b)
    {
        uint x = *(uint*)&a, y = *(uint*)&b;
        ref var known = ref vectors[(x * 31 + y) * 2654435769 >> 20];
        if (known is Vector2 v && *(uint*)&v.x == x && *(uint*)&v.y == y) return known;
        return known = new Vector2(a, b);
    }

    private static bool Enabled(ReadOnlySpan<byte> text) => text.Length == 7 && text.SequenceEqual(enabledBytes);
    private static bool White(byte c) => c is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';
    private static bool Ends(byte c) => White(c) || c is (byte)',' or (byte)']' or (byte)'}';

    private void Space()
    {
        while (at < end && White(*at)) at++;
    }

    private bool Comma()
    {
        Space();
        if (at == end || *at++ != ',') return false;
        Space();
        return at < end;
    }

    // Escapes and control characters go to the JSON reader.
    private bool Text(out ReadOnlySpan<byte> text)
    {
        text = default;
        if (at == end || *at != '"') return false;
        byte* p = ++at;
        while (p < end && *p != '"')
            if (*p < ' ' || *p++ == '\\') return false;
        if (p == end) return false;
        text = new ReadOnlySpan<byte>(at, (int)(p - at));
        at = p + 1;
        return true;
    }

    private bool Literal(out bool value)
    {
        value = end - at >= 4 && at[0] == 't' && at[1] == 'r' && at[2] == 'u' && at[3] == 'e';
        if (!value && !(end - at >= 5 && at[0] == 'f' && at[1] == 'a' && at[2] == 'l' && at[3] == 's' && at[4] == 'e')) return false;
        at += value ? 4 : 5;
        return at < end && Ends(*at);
    }

    private bool Pair(out float a, out float b)
    {
        b = 0;
        a = 0;
        if (at == end || *at++ != '[') return false;
        Space();
        if (!Part(out a) || !Comma() || !Part(out b)) return false;
        Space();
        return at < end && *at++ == ']';
    }

    private bool Part(out float value)
    {
        if (end - at < 5 || at[0] != 'n') return Number(out value, out _, out _);
        value = float.NaN;
        if (at[1] != 'u' || at[2] != 'l' || at[3] != 'l' || !Ends(at[4])) return false;
        at += 4;
        return true;
    }

    private bool Number(out float value, out int integer, out bool whole)
    {
        value = 0;
        integer = 0;
        whole = false;
        byte* p = at;
        bool negative = p < end && *p == '-';
        if (negative) p++;
        byte* digits = p;
        long n = 0;
        while (p < end && (uint)(*p - '0') <= 9 && p - digits <= 15) n = n * 10 + (*p++ - '0');
        int count = (int)(p - digits);
        if (count == 0 || count > 1 && *digits == '0' || p == end) return false;
        if (Ends(*p))
        {
            if (count > 9) return false;
            at = p;
            whole = true;
            value = integer = (int)(negative ? -n : n);
            return true;
        }
        if (*p++ != '.') return false;
        byte* fraction = p;
        while (p < end && (uint)(*p - '0') <= 9 && p - digits <= 16) n = n * 10 + (*p++ - '0');
        int places = (int)(p - fraction);
        // Both operands are exact and the quotient rounds once, as in the framework's parser. Negative zero differs there.
        if (places == 0 || p == end || !Ends(*p) || count + places > 15 || negative && n == 0) return false;
        at = p;
        double result = n / powers[places];
        value = (float)(negative ? -result : result);
        return true;
    }
}
