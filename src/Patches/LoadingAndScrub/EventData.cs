using System;
using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using HarmonyLib;
using Unity.Collections.LowLevel.Unsafe;

namespace Potato;

// Copies and reads the field tables of chart events without hashing. A table copy keeps the runtime's own arrays, so it
// relies on their layout. Works is false when the layout differs, and every caller then takes the ordinary route.
internal static class EventData
{
    // Same fields, in the same order, as the runtime's private entry.
    internal struct Entry<T>
    {
        internal int Hash, Next;
        internal string Key;
        internal T Value;
    }

    private static class Table<T>
    {
        private static AccessTools.FieldRef<Dictionary<string, T>, TField> Field<TField>(string name) =>
            AccessTools.FieldRefAccess<Dictionary<string, T>, TField>(name);
        internal static readonly AccessTools.FieldRef<Dictionary<string, T>, int[]> Buckets = Field<int[]>("_buckets");
        internal static readonly AccessTools.FieldRef<Dictionary<string, T>, Array> Entries = Field<Array>("_entries");
        internal static readonly AccessTools.FieldRef<Dictionary<string, T>, int> Count = Field<int>("_count");
        internal static readonly AccessTools.FieldRef<Dictionary<string, T>, int> Free = Field<int>("_freeCount");
        internal static readonly AccessTools.FieldRef<Dictionary<string, T>, int> Version = Field<int>("_version");
        internal static readonly AccessTools.FieldRef<Dictionary<string, T>, Dictionary<string, T>.KeyCollection> Keys =
            Field<Dictionary<string, T>.KeyCollection>("_keys");
        internal static readonly AccessTools.FieldRef<Dictionary<string, T>, Dictionary<string, T>.ValueCollection> Values =
            Field<Dictionary<string, T>.ValueCollection>("_values");
    }

    private static readonly AccessTools.FieldRef<LevelEvent, Dictionary<string, object>> fields =
        AccessTools.FieldRefAccess<LevelEvent, Dictionary<string, object>>("data");
    private static readonly Func<object, object> clone = (Func<object, object>)Delegate.CreateDelegate(typeof(Func<object, object>),
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic));
    internal static readonly bool Works = Check();

    internal static ref Dictionary<string, object> Data(LevelEvent e) => ref fields(e);

    private static bool Check()
    {
        try { return Check<object>(new object(), "text") && Check(true, false); }
        catch (Exception ex)
        {
            Main.Warn($"Event tables use the ordinary copy: {ex.Message}");
            return false;
        }
    }

    private static bool Check<T>(T first, T second)
    {
        var type = typeof(Dictionary<string, T>).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic).FieldType.GetElementType();
        var parts = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (parts.Length != 4 || parts[0].FieldType != typeof(int) || parts[1].FieldType != typeof(int) ||
            parts[2].FieldType != typeof(string) || parts[3].FieldType != typeof(T)) return false;
        var source = new Dictionary<string, T>(5) { ["a"] = first, ["b"] = second, ["c"] = first };
        _ = source.Keys;
        var copy = Clone(source);
        var entries = Entries(copy);
        if (entries[1].Key != "b" || !Equals(entries[1].Value, second)) return false;
        entries[1].Value = first;
        copy["d"] = second;
        copy.Remove("a");
        return source.Count == 3 && Equals(source["a"], first) && Equals(source["b"], second) && !source.ContainsKey("d") &&
            copy.Count == 3 && Equals(copy["b"], first) && Equals(copy["d"], second) && !copy.Keys.Equals(source.Keys) && copy.Keys.Count == 3;
    }

    internal static Entry<T>[] Entries<T>(Dictionary<string, T> table) =>
        UnsafeUtility.As<Array, Entry<T>[]>(ref Table<T>.Entries(table));

    internal static int Version<T>(Dictionary<string, T> table) => Table<T>.Version(table);

    internal static Dictionary<string, T> Clone<T>(Dictionary<string, T> source)
    {
        // The ordinary copy also closes the gaps that removals leave.
        if (Table<T>.Free(source) != 0 || Table<T>.Buckets(source) == null) return new Dictionary<string, T>(source);
        var copy = (Dictionary<string, T>)clone(source);
        Table<T>.Buckets(copy) = (int[])Table<T>.Buckets(source).Clone();
        Table<T>.Entries(copy) = (Array)Table<T>.Entries(source).Clone();
        Table<T>.Keys(copy) = null;
        Table<T>.Values(copy) = null;
        return copy;
    }

    private static readonly MethodBase copy = AccessTools.DeclaredMethod(typeof(LevelEvent), "Copy");
    private static readonly MethodBase create = AccessTools.DeclaredConstructor(typeof(LevelEvent), new[] { typeof(int), typeof(LevelEventType),
        typeof(LevelEventInfo), typeof(Dictionary<string, object>), typeof(Dictionary<string, bool>), typeof(bool), typeof(bool), typeof(bool) });

    // Another mod's hook on the copy must run. Ask once for a batch, because the answer is slow.
    internal static Func<LevelEvent, LevelEvent> Copier() =>
        Works && RenderGuard.Exclusive(copy) && RenderGuard.Exclusive(create) ? Copy : static e => e.Copy();

    private static LevelEvent Copy(LevelEvent source) => With(source, Clone(fields(source)), Clone(source.disabled));

    internal static LevelEvent With(LevelEvent source, Dictionary<string, object> data, Dictionary<string, bool> disabled)
    {
        var result = (LevelEvent)clone(source);
        fields(result) = data;
        result.disabled = disabled;
        result.realEvents = new();
        result.isFake = false;
        return result;
    }

    // Shares every table with its source until Fill gives it its own.
    internal static LevelEvent Outline(LevelEvent source) => (LevelEvent)clone(source);

    internal static void Fill(LevelEvent outline, LevelEvent full)
    {
        outline.disabled = full.disabled;
        outline.realEvents = full.realEvents;
        fields(outline) = fields(full);
    }

    internal static int Find<T>(Dictionary<string, T> table, string key)
    {
        var entries = Entries(table);
        for (int i = 0, count = Table<T>.Count(table); i < count; i++)
            if (entries[i].Key == key) return i;
        return -1;
    }
}

// One named field of chart events. Events of one type share their layout, so the position found last is tried first.
internal sealed class EventField
{
    private sealed class Hint
    {
        internal string Key;
        internal int Index;
    }

    private readonly string name;
    private readonly Hint[] values = new Hint[256], switches = new Hint[256];

    internal EventField(string name) => this.name = name;

    private bool Find<T>(Dictionary<string, T> table, Hint[] hints, int type, out T value)
    {
        if (!EventData.Works || (uint)type >= (uint)hints.Length) return table.TryGetValue(name, out value);
        var hint = hints[type];
        var entries = EventData.Entries(table);
        // A removed entry has no key.
        if (hint != null && entries != null && hint.Index < entries.Length && ReferenceEquals(entries[hint.Index].Key, hint.Key))
        {
            value = entries[hint.Index].Value;
            return true;
        }
        if (!table.TryGetValue(name, out value)) return false;
        int at = EventData.Find(table, name);
        if (at >= 0) hints[type] = new Hint { Key = EventData.Entries(table)[at].Key, Index = at };
        return true;
    }

    // As LevelEvent.Get.
    internal T Get<T>(LevelEvent e) =>
        Find(EventData.Data(e), values, (int)e.eventType, out var value) && value is T result ? result : e.Get<T>(name);

    // False leaves a missing field or another type to the game's own code.
    internal bool TryGet<T>(LevelEvent e, out T result)
    {
        if (Find(EventData.Data(e), values, (int)e.eventType, out var value) && value is T typed) { result = typed; return true; }
        result = default;
        return false;
    }

    internal bool TrySwitch(LevelEvent e, out bool disabled) => Find(e.disabled, switches, (int)e.eventType, out disabled);

    internal bool Used(LevelEvent e) => TrySwitch(e, out bool disabled) && !disabled;
}
