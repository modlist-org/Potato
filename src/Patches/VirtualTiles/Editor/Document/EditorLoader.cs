using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using ADOFAI;
using ADOFAI.Editor.Models;
using HarmonyLib;
using UnityEngine;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed class EditorLoader : IEditorLoader
{
    internal EditorLoader() { }

    public OpenRoute Probe(string path, VirtualTileMode mode, out string reason)
    {
        reason = null;
        // Validate once in the cancellable worker, never on the file-picker thread.
        return mode == VirtualTileMode.Off ? OpenRoute.Stock : OpenRoute.Virtual;
    }

    public IEnumerator Open(string path, CancellationToken token, Action<IEditorDocument> ready,
        Action<LoadResult, string, int> fail)
    {
        var task = Task.Run(() => StreamingChartLoader.Scan(path, token, true), token);
        while (!task.IsCompleted) yield return null;
        ChartDraft draft;
        try { draft = task.GetAwaiter().GetResult(); }
        catch (Exception ex) { fail(LoadResult.Error, ex.Message, 0); yield break; }
        using (draft)
        {
            int floors = draft.LogicalFloorCount;
            if (draft.Status != LoadResult.Successful) { fail(draft.Status, draft.Reason, floors); yield break; }
            GcPace.Loaded();
            TexturePrefetch.Start(path, draft);
            var doc = new EditorDocument();
            bool complete = false;
            try
            {
                IEnumerator bind = doc.Bind(draft, token);
                while (true)
                {
                    try { if (!bind.MoveNext()) break; }
                    catch (Exception ex)
                    {
                        fail(draft.Status == LoadResult.Successful ? LoadResult.Error : draft.Status, ex.Message, floors);
                        yield break;
                    }
                    TexturePrefetch.PumpFrame();
                    yield return null;
                }
                complete = true;
                ready(doc);
            }
            finally { if (!complete) doc.Dispose(); }
        }
    }

    public IEditorDocument New(LevelData defaults) => new EditorDocument(defaults);
}

internal sealed partial class EditorDocument
{
    private Dictionary<string, byte[]> extensions = new();

    internal EditorDocument() { }

    internal EditorDocument(LevelData defaults)
    {
        if (defaults == null || defaults.isOldLevel) throw new ArgumentException("Mesh level required");
        var angles = defaults.angleData.ToArray();
        Facade = defaults;
        Facade.pathData = "";
        Facade.angleData = new();
        Facade.version = 19;
        using var draft = new ChartDraft { Angles = angles, TwirlBits = new ulong[1 + angles.Length / 64],
            Extensions = extensions, LogicalFloorCount = angles.Length + 1 };
        Initialize(draft);
        current.SettingsRaw = EncodeSettings(current.Settings, null);
    }

    private void Initialize(ChartDraft draft)
    {
        current = new State { Settings = Facade.settings, SettingsRaw = draft.SettingsSource, LegacyPath = draft.LegacyPath };
        for (int i = 0; i < current.Settings.Length; i++) current.Settings[i] = Clone(current.Settings[i]);
        int count = draft.LogicalFloorCount;
        for (int i = 0; i < count;)
        {
            int n = Math.Min(Block, count - i);
            var p = new Page(n, Reserve(n));
            int skip = i == 0 ? 1 : 0;
            Array.Copy(draft.Angles, i + skip - 1, p.Angles, skip, n - skip);
            Array.Copy(draft.TwirlBits, i >> 6, p.Bits, 0, p.Bits.Length);
            current.Pages.Add(p);
            i += n;
        }
        current.Index();
        Store = new VirtualFloorStore(draft);
    }

    internal IEnumerator Bind(ChartDraft draft, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var decoder = new FloorCompiler.Decoder();
        Facade = decoder.Settings(draft, out draft.Status);
        if (Facade == null) throw new FormatException(draft.Status.ToString());
        if (draft.TwirlCount > 0 && !new LevelEvent(0, E.Twirl).info.isActive)
            throw new FormatException("Twirl is unavailable");
        extensions = draft.Extensions;
        Initialize(draft);
        current.SettingsRaw = EncodeSettings(current.Settings, draft.SettingsSource);
        var watch = Stopwatch.StartNew();
        var reader = new EventRowReader();
        var decoded = new[] { new Decoded(draft.Actions), new Decoded(draft.Decorations) };
        if (Parallel(draft.Actions.Count + draft.Decorations.Count, 256) && RowsAreStock())
        {
            var work = Task.Run(() => DecodeRows(draft, decoded, token));
            while (!work.IsCompleted) yield return null;
            work.GetAwaiter().GetResult();
            int twinCount = 0;
            foreach (var d in decoded)
            {
                if (d.Rows == draft.Decorations) continue;
                foreach (var copy in d.Copies)
                    if (copy != null) twinCount++;
            }
            twins = new(twinCount);
            watch.Restart();
        }
        int unbuiltCount = 0;
        var pageCounts = new int[current.Pages.Count];
        int floorLimit = draft.LogicalFloorCount;
        foreach (var (rows, _, values, copies, tags) in decoded)
        {
            bool deco = rows == draft.Decorations;
            for (int i = 0; i < values.Length; i++)
            {
                if (deco)
                {
                    if (values[i] != null && ReferenceEquals(copies[i], values[i])) unbuiltCount++;
                }
                else
                {
                    if (tags[i] != null) unbuiltCount++;
                    int fl = rows[i].Floor;
                    if ((uint)fl < (uint)floorLimit) pageCounts[fl / Block]++;
                }
            }
        }
        if (current.Decorations.Capacity < draft.Decorations.Count) current.Decorations.Capacity = draft.Decorations.Count;
        for (int p = 0; p < pageCounts.Length; p++)
            if (current.Pages[p].Rows.Capacity < pageCounts[p]) current.Pages[p].Rows.Capacity = pageCounts[p];
        unbuilt = new(unbuiltCount);
        var dlcCache = new byte[256];
        foreach (var (rows, sources, values, copies, tags) in decoded)
        {
            bool isDecoList = rows == draft.Decorations;
            for (int i = 0; i < values.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = rows[i];
                bool decoration = isDecoList;
                var raw = sources[i] ?? (row.Length == 0 ? null : draft.Source(row));
                var e = values[i] ?? (raw == null ? null : decoder.Decode(draft, row, raw));
                if (e != null)
                {
                    if (e.info == null || e.eventType != e.info.type ||
                        (row.TypeId == -1 ? EventRouteTable.IsKnown(e.eventType) : e.eventType != (E)row.TypeId))
                        throw new FormatException("Unknown event type");
                    int t = (int)e.eventType;
                    bool dlcOk;
                    if ((uint)t < (uint)dlcCache.Length)
                    {
                        byte st = dlcCache[t];
                        if (st == 0) dlcCache[t] = st = (byte)(e.info.taroDLCCheck ? 2 : 1);
                        dlcOk = st == 2;
                    }
                    else dlcOk = e.info.taroDLCCheck;
                    if (!dlcOk)
                    {
                        draft.Status = LoadResult.TaroDLCRequired;
                        throw new FormatException("Required DLC missing");
                    }
                    if (decoration && !e.IsDecoration) throw new FormatException("Invalid decoration");
                    if (!decoration && (uint)e.floor >= floorLimit) continue;
                    decoration |= e.IsDecoration;
                    if (draft.Version <= 16) raw = MigrateRow(e, raw, draft.Version);
                }
                bool later = isDecoList && e != null && ReferenceEquals(copies[i], e);
                if (copies[i] != null && !later) twins.Add(e, copies[i]);
                if (decoration)
                {
                    current.Decorations.Add(later ? new Item(row.Floor, Reserve(1), null, raw, Unbuilt()) : new Item(row.Floor, Reserve(1), e, raw));
                }
                else
                    current.Pages[row.Floor / Block].Rows.Add(tags[i] != null ? new Item(row.Floor % Block, Reserve(1), null, raw, Unbuilt()) :
                        new Item(row.Floor % Block, Reserve(1), e, raw));

                Later Unbuilt()
                {
                    reader.Prepare(row.TypeId);
                    var result = new Later(reader, sources[i], row.TypeId, e, tags[i]);
                    unbuilt.Add(result);
                    return result;
                }
                if ((i & 255) == 255 && watch.ElapsedMilliseconds >= 12) { yield return null; watch.Restart(); }
            }
        }
        foreach (var pause in decoder.Timing)
        {
            var page = current.Pages[pause.floor / Block];
            int local = pause.floor % Block;
            page.Rows.Insert(page.Lower(local + 1), new Item(local, Reserve(1), pause, EncodeAction(pause, default)));
        }
        // A page only reads its own rows.
        System.Threading.Tasks.Parallel.ForEach(current.Pages, page => page.Index());
        current.Index();
        current.IndexDecorations();
        token.ThrowIfCancellationRequested();
        PublishFacade(current, true, true, false);
        twins = null;
    }

    private List<Later> unbuilt;

    // The first Play reads every move, and the first edit of a decoration reads every decoration. Do that beforehand, once
    // the chart is on screen.
    internal void BuildRows()
    {
        var rows = unbuilt;
        unbuilt = null;
        if (rows == null || rows.Count == 0) return;
        Task.Run(() =>
        {
            try { for (int i = 0; i < rows.Count && current != null; i++) _ = rows[i].Value; }
            catch (Exception) { } // The reader that needs the row gets the error.
        });
    }

    // Copies for the facade, made beside the rows while the images load.
    private Dictionary<LevelEvent, LevelEvent> twins;

    private sealed class Decoded
    {
        internal readonly List<ActionRef> Rows;
        internal readonly byte[][] Sources;
        internal readonly LevelEvent[] Values, Copies;
        internal readonly string[] Tags;

        internal Decoded(List<ActionRef> rows)
        {
            Rows = rows;
            Sources = new byte[rows.Count][];
            Values = new LevelEvent[rows.Count];
            Copies = new LevelEvent[rows.Count];
            Tags = new string[rows.Count];
        }

        internal void Deconstruct(out List<ActionRef> rows, out byte[][] sources, out LevelEvent[] values, out LevelEvent[] copies, out string[] tags) =>
            (rows, sources, values, copies, tags) = (Rows, Sources, Values, Copies, Tags);
    }

    private static bool Parallel(int count, int least = 4096) => count >= least && Environment.ProcessorCount > 2;

    // The player's allocator has one lock. More than two threads only wait for each other.
    private static readonly ParallelOptions pair = new() { MaxDegreeOfParallelism = 2 };
    private static void Split(int count, Action<int, int> body) =>
        System.Threading.Tasks.Parallel.For(0, (count + 1023) / 1024, pair, part => body(part * 1024, Math.Min(count, part * 1024 + 1024)));

    // Another mod's hook on these may use Unity, which only the main thread can.
    private static bool RowsAreStock() =>
        RenderGuard.Exclusive(AccessTools.Constructor(typeof(LevelEvent), new[] { typeof(Dictionary<string, object>) })) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "Decode")) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "Copy")) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "FixDefaultValues"));

    // The actions and decorations of a chart that opens for the game itself. Null leaves all rows to the caller.
    internal static (LevelEvent[] Actions, LevelEvent[] Decorations)? DecodeRows(ChartDraft draft)
    {
        // The row reader is worth it for small charts too: the route of the game takes many times as long.
        if (!Parallel(draft.Actions.Count + draft.Decorations.Count, 256) || !RowsAreStock()) return null;
        var decoded = new[] { new Decoded(draft.Actions), new Decoded(draft.Decorations) };
        var work = Task.Run(() => DecodeRows(draft, decoded, default, false));
        // The image workers run out of memory to fill while this thread waits.
        while (!work.Wait(1)) TexturePrefetch.PumpFrame(false);
        return (decoded[0].Values, decoded[1].Values);
    }

    // Leaves a row null when it needs the main thread or fails there, so the order of effects and errors stays the same.
    private static void DecodeRows(ChartDraft draft, Decoded[] decoded, CancellationToken token, bool edit = true)
    {
        using var readers = new ThreadLocal<EventRowReader>(() => new());
        var copier = EventData.Copier();
        foreach (var (rows, sources, values, copies, tags) in decoded) Split(rows.Count, (first, end) =>
        {
            FastJsonAndDecodeModule.EnterDecode(out var prior);
            try
            {
                for (int i = first; i < end && !token.IsCancellationRequested; i++)
                {
                    var row = rows[i];
                    if (row.Length == 0) continue;
                    // Pauses pair with the migrated timing. Repeated positions copy the previous one.
                    bool main = (E)row.TypeId is E.Pause or E.FreeRoam or E.PositionTrack;
                    if (main && !edit) continue;
                    // Only the document keeps the text of a row.
                    int offset = 0;
                    var source = edit ? sources[i] = draft.Source(row) : draft.Record(row, out offset);
                    if (main) continue;
                    // MigrateRow rewrites the rows of version 7 and leaves the moves of every other version alone.
                    if (edit && row.TypeId == (int)E.MoveDecorations && draft.Version != 7 &&
                        (values[i] = readers.Value.Outline(source, row.TypeId, out tags[i])) != null) continue;
                    // Version 7 has another name for the switch of a row, which only the decoder below translates.
                    if (draft.Version != 7 && (values[i] = readers.Value.Read(source, offset, row.Length, row.TypeId)) != null)
                    {
                        if (!edit) continue;
                        // The game gets the decoded decoration itself, and the document decodes its own when it needs one.
                        if (rows == draft.Decorations && values[i].IsDecoration) copies[i] = Private(values[i]);
                        // The game and the document share a move, as they do when it starts as an outline.
                        else if (row.TypeId == (int)E.MoveDecorations && InFacade(values[i])) copies[i] = Private(values[i]);
                        else if (InFacade(values[i])) copies[i] = Twin(values[i], copier);
                        continue;
                    }
                    try
                    {
                        var fields = draft.Decode(row);
                        // The game's component migration reads the open level.
                        if (fields.TryGetValue("components", out var text) && text is not "") continue;
                        values[i] = new LevelEvent(fields);
                    }
                    catch (Exception) { }
                }
            }
            finally { FastJsonAndDecodeModule.LeaveDecode(prior); }
        });
    }

    internal static void Restore(LevelEvent value, LevelEvent copy)
    {
        value.floor = copy.floor;
        value.active = copy.active;
        value.visible = copy.visible;
        value.locked = copy.locked;
        value.eventType = copy.eventType;
        value.disabled = copy.disabled;
        value.GetData().Clear();
        foreach (var pair in copy.GetData()) value[pair.Key] = pair.Value;
    }

    // Like Clone, but values that nobody can change stay shared without another lookup.
    private static LevelEvent Twin(LevelEvent source, Func<LevelEvent, LevelEvent> copier)
    {
        var copy = copier(source);
        foreach (var pair in source.GetData())
            if (Shared(pair.Value)) copy[pair.Key] = Deep(pair.Value);
        return copy;
    }

    private static bool Shared(object value) =>
        value is not (null or string or int or float or bool or Enum or Vector2 or Tuple<int, TileRelativeTo> or Tuple<float, float>);

    // Fields missing from the row hold the default object of their type.
    private static LevelEvent Private(LevelEvent e)
    {
        List<KeyValuePair<string, object>> shared = null;
        foreach (var pair in e.GetData())
            if (Shared(pair.Value)) (shared ??= new()).Add(pair);
        if (shared != null) foreach (var pair in shared) e[pair.Key] = Deep(pair.Value);
        return e;
    }

    private static bool InFacadeCore(LevelEvent e) =>
        EventRouteTable.Route(e.eventType) != VirtualEventRoute.Data || e.IsDecoration ||
        e.eventType is E.SetHitsound or E.SetHoldSound or E.ColorTrack or E.ChangeTrack || e.ContainsKey("bgImage");

    private static bool InFacade(LevelEvent e) => InFacadeCore(e) && e.info.isActive;

    private static bool IsActive(LevelEvent e, Span<byte> activeTypes)
    {
        int t = (int)e.eventType;
        if ((uint)t < (uint)activeTypes.Length)
        {
            byte st = activeTypes[t];
            if (st == 0) activeTypes[t] = st = (byte)(e.info.isActive ? 2 : 1);
            return st == 2;
        }
        return e.info.isActive;
    }

    private struct Shown
    {
        internal long Key;
        internal byte[] Raw;
        internal LevelEvent Event;
        internal Dictionary<string, object> Data;
        internal Dictionary<string, bool> Disabled;
        internal int Values, Switches, Flags;
    }

    private static int Flags(LevelEvent e) => (int)e.eventType << 3 | (e.active ? 1 : 0) | (e.visible ? 2 : 0) | (e.locked ? 4 : 0);

    // Counting writes misses a change inside a value. Only these kinds of fields hold such values.
    private static bool Loose(LevelEvent e, Span<byte> looseTypes)
    {
        int t = (int)e.eventType;
        byte state = (uint)t < (uint)looseTypes.Length ? looseTypes[t] : (byte)0;
        if (state == 0)
        {
            state = 1;
            foreach (var property in e.info.propertiesInfo.Values)
                if (property.type is PropertyType.MinMaxGradient or PropertyType.List or PropertyType.Array or
                    PropertyType.FilterProperties or PropertyType.NotAssigned) state = 2;
            if ((uint)t < (uint)looseTypes.Length) looseTypes[t] = state;
        }
        if (state == 1) return false;
        foreach (var pair in e.GetData())
            if (Shared(pair.Value) && pair.Value is not (Tuple<float, float> or Tuple<Vector2, Vector2> or
                SerializedMinMaxGradient { gradient1: null, gradient2: null })) return true;
        return false;
    }

    // The rows behind the events and decorations of Facade, so that an edit copies only what it changes.
    private Shown[] shown, shownDecorations;

    // The published events of rows that an edit left alone. A table counts its writes, so an event that someone else
    // changed is copied again.
    private static LevelEvent[] Known(List<Item> rows, Shown[] previous)
    {
        if (previous == null) return null;
        var known = new LevelEvent[rows.Count];
        Dictionary<long, int> places = null;
        for (int i = 0, j = 0; i < known.Length; i++)
        {
            var row = rows[i];
            if (j == previous.Length || previous[j].Key != row.Key)
            {
                if (places == null)
                {
                    places = new(previous.Length);
                    for (int k = 0; k < previous.Length; k++) places[previous[k].Key] = k;
                }
                if (!places.TryGetValue(row.Key, out int at)) continue;
                j = at;
            }
            ref var old = ref previous[j++];
            var e = old.Event;
            if (e == null) continue;
            if (ReferenceEquals(e, row.Built))
            {
                // The document's own row keeps the floor of its text, which saving relies on. Whatever changed it changed both.
                if (e.floor == row.Floor) known[i] = e;
                continue;
            }
            if (old.Raw == row.Raw && Flags(e) == old.Flags && !e.isFake && e.realEvents is not { Count: > 0 } &&
                EventData.Data(e) == old.Data && e.disabled == old.Disabled &&
                EventData.Version(old.Data) == old.Values && EventData.Version(old.Disabled) == old.Switches) known[i] = e;
        }
        return known;
    }

    private static void Show(List<Item> rows, LevelEvent[] events, ref Shown[] target)
    {
        if (!EventData.Works) return;
        target = new Shown[events.Length];
        Span<byte> looseTypes = stackalloc byte[256];
        for (int i = 0; i < events.Length; i++)
        {
            var e = events[i];
            var data = EventData.Data(e);
            target[i] = new Shown { Key = rows[i].Key, Raw = rows[i].Raw, Event = Loose(e, looseTypes) ? null : e, Data = data,
                Disabled = e.disabled, Values = EventData.Version(data), Switches = EventData.Version(e.disabled), Flags = Flags(e) };
        }
    }

    private LevelEvent[] Copies(List<Item> rows, LevelEvent[] known = null)
    {
        var copies = new LevelEvent[rows.Count];
        var copier = EventData.Copier();
        void Copy(int first, int end)
        {
            for (int i = first; i < end; i++)
            {
                if (known?[i] is { } same)
                {
                    same.floor = rows[i].Floor;
                    copies[i] = same;
                    continue;
                }
                if (rows[i].Later?.Publish() is { } decoded)
                {
                    decoded.floor = rows[i].Floor;
                    copies[i] = decoded;
                    continue;
                }
                var source = rows[i].Value;
                if (source == null) copies[i] = rows[i].Copy(rows[i].Floor);
                else
                {
                    if (twins == null || !twins.TryGetValue(source, out copies[i])) copies[i] = Twin(source, copier);
                    copies[i].floor = rows[i].Floor;
                }
            }
        }
        if (Parallel(rows.Count) && RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "Copy")))
            Split(rows.Count, Copy);
        else Copy(0, rows.Count);
        return copies;
    }

    // The decorations that the game gets.
    private static List<Item> InGame(State state)
    {
        Span<byte> activeTypes = stackalloc byte[256];
        var src = state.Decorations;
        var result = new List<Item>(src.Count);
        for (int i = 0, n = src.Count; i < n; i++)
        {
            var row = src[i];
            if (row.Later != null ? row.Later.InGame : IsActive(row.Value, activeTypes))
                result.Add(row);
        }
        return result;
    }

    private void PublishFacade(State state, bool actions, bool decorations, bool settings)
    {
        if (settings)
        {
            // Inspector controls can retain a settings reference across commits and history moves.
            var targets = Facade.settings;
            for (int i = 0; i < targets.Length; i++) Restore(targets[i], Clone(state.Settings[i]));
        }
        Span<byte> activeTypes = stackalloc byte[256];
        if (actions)
        {
            int totalRows = 0;
            for (int i = 0; i < state.Pages.Count; i++) totalRows += state.Pages[i].Rows.Count;
            var events = new EventsArray<LevelEvent>();
            var rows = new List<Item>(totalRows);
            for (int i = 0; i < state.Pages.Count; i++)
            {
                var pageRows = state.Pages[i].Rows;
                int floorBase = state.First[i];
                for (int j = 0, n = pageRows.Count; j < n; j++)
                {
                    var row = pageRows[j];
                    if (row.Outline is { } e && InFacadeCore(e) && IsActive(e, activeTypes))
                        rows.Add(row.At(floorBase + row.Floor));
                }
            }
            events.Capacity = rows.Count;
            var copies = Copies(rows, Known(rows, shown));
            Show(rows, copies, ref shown);
            events.AddRange(copies);
            Facade.levelEvents = events;
        }
        if (decorations)
        {
            var vector = new DecorationsArray<LevelEvent>();
            // DecorationsArray.Add notifies the installed scene, even while preparing a candidate.
            List<LevelEvent> entries = vector;
            var decRows = InGame(state);
            entries.Capacity = decRows.Count;
            var decCopies = Copies(decRows, Known(decRows, shownDecorations));
            Show(decRows, decCopies, ref shownDecorations);
            entries.AddRange(decCopies);
            Facade.decorations = vector;
        }
    }
}
