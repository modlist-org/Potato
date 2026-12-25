using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using ADOFAI;
using ADOFAI.Editor.Models;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed partial class EditorDocument
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static LevelEvent Clone(LevelEvent source)
    {
        var copy = source.Copy();
        foreach (var pair in source.GetData()) copy[pair.Key] = Deep(pair.Value);
        return copy;
    }

    private static object Deep(object value)
    {
        if (value is Dictionary<string, object> dict)
        {
            var result = new Dictionary<string, object>();
            foreach (var pair in dict) result.Add(pair.Key, Deep(pair.Value));
            return result;
        }
        if (value is List<object> list) return list.ConvertAll(Deep);
        if (value is object[] array) return Array.ConvertAll(array, Deep);
        if (value is SerializedMinMaxGradient g)
        {
            if (g.gradient1.HasValue) g.gradient1 = CopyGradient(g.gradient1.Value);
            if (g.gradient2.HasValue) g.gradient2 = CopyGradient(g.gradient2.Value);
            return g;
        }
        return value;
    }

    private static SerializedGradient CopyGradient(SerializedGradient g)
    {
        g.alphaKeys = (SerializedGradient.AlphaKey[])g.alphaKeys?.Clone();
        g.colorKeys = (SerializedGradient.ColorKey[])g.colorKeys?.Clone();
        return g;
    }

    private static string Number(float value)
    {
        if (!float.IsFinite(value)) throw new FormatException("Invalid chart number");
        string text = value.ToString("R", Invariant);
        int exponent = text.IndexOf('E');
        return exponent > 0 && !text.Contains(".") ? text.Insert(exponent, ".0") : text;
    }

    // Use the game's serializer for individual property values only.
    private static readonly Func<object, string> Serialize = (Func<object, string>)Delegate.CreateDelegate(
        typeof(Func<object, string>), Type.GetType("Newtonsoft.Json.JsonConvert, Newtonsoft.Json", true)
            .GetMethod("SerializeObject", new[] { typeof(object) }) ?? throw new MissingMethodException("SerializeObject(object)"));

    private static string Json(object value)
    {
        if (value is float f) return Number(f);
        if (value is double d && !double.IsFinite(d)) throw new FormatException("Invalid chart number");
        return Serialize(value);
    }

    // Retain untouched values as tokens, including unknown nested properties and their numeric precision.
    private static Dictionary<string, string> Fields(byte[] raw)
    {
        var fields = new Dictionary<string, string>();
        if (raw == null) return fields;
        string text = Utf8.GetString(raw);
        int i = 1;
        void StringEnd()
        {
            i++;
            while (text[i] != '"') { if (text[i] == '\\') i++; i++; }
            i++;
        }
        while (true)
        {
            while (char.IsWhiteSpace(text[i]) || text[i] == ',') i++;
            if (text[i] == '}') return fields;
            int start = i;
            StringEnd();
            string key = (string)FastJsonParser.Parse(text.Substring(start, i - start));
            while (text[i++] != ':') { }
            start = i;
            int depth = 0;
            while (depth > 0 || text[i] != ',' && text[i] != '}')
            {
                if (text[i] == '"') { StringEnd(); continue; }
                if (text[i] is '{' or '[') depth++;
                else if (text[i] is '}' or ']') depth--;
                i++;
            }
            fields[key] = text.Substring(start, i - start).Trim();
        }
    }

    private static byte[] Encode(Dictionary<string, string> fields)
    {
        var text = new StringBuilder("{");
        foreach (var pair in fields)
        {
            if (text.Length > 1) text.Append(',');
            text.Append(Json(pair.Key)).Append(':').Append(pair.Value);
            if (text.Length > 32 << 20) throw new FormatException("Oversized editor record");
        }
        byte[] bytes = Utf8.GetBytes(text.Append('}').ToString());
        if (bytes.Length > 32 << 20) throw new FormatException("Oversized editor record");
        return bytes;
    }

    private static void Merge(Dictionary<string, string> fields, LevelEvent value, LevelEvent old, bool settings)
    {
        var encoded = value.Encode(settings);
        var prior = old?.Encode(settings);
        if (prior != null)
            foreach (string key in prior.Keys)
                if (!encoded.ContainsKey(key)) fields.Remove(key);
        foreach (var pair in encoded)
        {
            string next = value.GetData().TryGetValue(pair.Key, out var data) && data is float f
                ? Number(f) : Json(pair.Value);
            if (prior != null && prior.TryGetValue(pair.Key, out var before))
            {
                string previous = old.GetData().TryGetValue(pair.Key, out var original) && original is float number
                    ? Number(number) : Json(before);
                if (next == previous) continue;
                if (fields.TryGetValue(pair.Key, out string raw)) next = MergeNested(raw, previous, next);
            }
            fields[pair.Key] = next;
        }
    }

    private static string MergeNested(string raw, string before, string after)
    {
        if (raw.Length == 0 || raw[0] != '{' || before[0] != '{' || after[0] != '{') return after;
        var original = Fields(Utf8.GetBytes(raw));
        var prior = Fields(Utf8.GetBytes(before));
        var changed = Fields(Utf8.GetBytes(after));
        foreach (string key in prior.Keys)
            if (!changed.ContainsKey(key)) original.Remove(key);
        foreach (var pair in changed)
        {
            if (prior.TryGetValue(pair.Key, out string previous) && original.TryGetValue(pair.Key, out string token))
            {
                if (previous != pair.Value) original[pair.Key] = MergeNested(token, previous, pair.Value);
            }
            else original[pair.Key] = pair.Value;
        }
        return Utf8.GetString(Encode(original));
    }

    private byte[] EncodeSettings(LevelEvent[] values, byte[] raw, LevelEvent changed = null, LevelEvent old = null)
    {
        var fields = Fields(raw);
        if (changed != null) Merge(fields, changed, old, true);
        else if (raw == null)
            for (int i = 0; i < 6; i++) Merge(fields, values[i], null, true);
        fields["version"] = "19";
        if (Facade.version < 19 && changed == null && fields.TryGetValue("defaultBGShapeType", out var shape) &&
            FastJsonParser.Parse(shape, false) as string == "none")
            fields.Remove("defaultBGShapeType");
        if (Facade.version < 2 && changed == null) fields["pitch"] = Json(Facade.pitch);
        fields["legacyFlash"] = Json(Facade.legacyFlash);
        fields["legacyCamRelativeTo"] = Json(Facade.legacyCamRelativeTo);
        fields["legacySpriteTiles"] = "false";
        fields["legacyTween"] = Json(Facade.legacyTween);
        fields["disableV15Features"] = Json(Facade.disableV15Features);
        return Encode(fields);
    }

    private static byte[] MigrateRow(LevelEvent value, byte[] raw, int version)
    {
        if (version == 7) raw = Utf8.GetBytes(ChartDraft.MigrateV7(Utf8.GetString(raw)));
        if (version >= 9 && value.eventType is E.Pause or E.FreeRoam)
        {
            var fields = Fields(raw);
            fields["duration"] = Json(value["duration"]);
            return Encode(fields);
        }
        if (version <= 12 && value.IsDecoration && !string.IsNullOrEmpty(value.GetString("components")))
            return EncodeAction(value, new Item(value.floor, 0, null, raw));
        return raw;
    }

    private static byte[] EncodeAction(LevelEvent value, Item old)
    {
        var fields = Fields(old.Raw);
        Merge(fields, value, old.Value, false);
        if (value.floor < 0) fields.Remove("floor");
        else fields["floor"] = value.floor.ToString(Invariant);
        fields["eventType"] = Json(value.info.name);
        return Encode(fields);
    }

    private static void WriteItem(Stream stream, Item row, int floor)
    {
        var raw = row.Raw;
        if (row.Value.floor != floor)
        {
            var fields = Fields(row.Raw);
            fields["floor"] = floor.ToString(Invariant);
            raw = Encode(fields);
        }
        stream.Write(raw, 0, raw.Length);
    }

    private static readonly byte[] Prefix = Utf8.GetBytes("{\"floor\":");
    private static readonly byte[] Suffix = Utf8.GetBytes(",\"eventType\":\"Twirl\"}");

    public void WriteTemp(string temp, long revision, CancellationToken token)
    {
        CheckRevision(revision, true);
        var snapshot = current;
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 << 10);
        using var writer = new StreamWriter(stream, Utf8, 256 << 10);
        var numbers = new string[1000];
        var buffer = new byte[Prefix.Length + 10 + Suffix.Length + 1];
        Buffer.BlockCopy(Suffix, 0, buffer, buffer.Length - Suffix.Length, Suffix.Length);
        int floor = 0;
        if (snapshot.LegacyPath != null)
        {
            writer.Write("{\"pathData\":");
            writer.Write(Json(snapshot.LegacyPath));
            writer.Write(",\"settings\":");
            var fields = Fields(snapshot.SettingsRaw);
            fields["legacySpriteTiles"] = "true";
            writer.Write(Utf8.GetString(Encode(fields)));
        }
        else
        {
            writer.Write("{\"angleData\":[");
            foreach (var p in snapshot.Pages)
            {
                token.ThrowIfCancellationRequested();
                foreach (float angle in p.Angles)
                {
                    if (floor++ == 0) continue;
                    if (floor > 2) writer.Write(',');
                    int slot = (int)angle;
                    writer.Write((uint)slot < numbers.Length && angle == slot ?
                        numbers[slot] ??= Number(angle) : Number(angle));
                }
            }
            writer.Write("],\"settings\":");
            writer.Write(Utf8.GetString(snapshot.SettingsRaw));
        }
        writer.Write(",\"actions\":[");
        writer.Flush();
        floor = 0;
        bool comma = false;
        foreach (var p in snapshot.Pages)
        {
            token.ThrowIfCancellationRequested();
            int cursor = 0;
            for (int i = 0; i < p.Length; i++, floor++)
            {
                if (p.Has(i)) Twirl(floor);
                while (cursor < p.Rows.Count && p.Rows[cursor].Floor == i)
                {
                    var row = p.Rows[cursor++];
                    if (row.Value == null) Twirl(floor);
                    else
                    {
                        if (comma) stream.WriteByte((byte)',');
                        comma = true;
                        WriteItem(stream, row, floor);
                    }
                }
            }
        }
        writer.Write("],\"decorations\":[");
        writer.Flush();
        for (int i = 0; i < snapshot.Decorations.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (i != 0) stream.WriteByte((byte)',');
            var row = snapshot.Decorations[i];
            WriteItem(stream, row, row.Floor);
        }
        writer.Write(']');
        foreach (var pair in extensions)
        {
            writer.Write(','); writer.Write(Json(pair.Key)); writer.Write(':'); writer.Write(Utf8.GetString(pair.Value));
        }
        writer.Write("}\n");
        token.ThrowIfCancellationRequested();
        CheckRevision(revision, true);
        writer.Flush();
        stream.Flush(true);

        void Twirl(int id)
        {
            int i = buffer.Length - Suffix.Length;
            do { buffer[--i] = (byte)('0' + id % 10); id /= 10; } while (id != 0);
            i -= Prefix.Length;
            Buffer.BlockCopy(Prefix, 0, buffer, i, Prefix.Length);
            if (comma) buffer[--i] = (byte)',';
            comma = true;
            stream.Write(buffer, i, buffer.Length - i);
        }
    }

    public void MarkSaved(long stateId)
    {
        if (StateId != stateId) throw new InvalidOperationException("Saved revision changed");
        SavedStateId = stateId;
    }
}
