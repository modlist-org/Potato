using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using ADOFAI;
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
        Action<LoadResult, string> fail)
    {
        var task = Task.Run(() => StreamingChartLoader.Scan(path, token, true), token);
        while (!task.IsCompleted) yield return null;
        ChartDraft draft;
        try { draft = task.GetAwaiter().GetResult(); }
        catch (Exception ex) { fail(LoadResult.Error, ex.Message); yield break; }
        using (draft)
        {
            if (draft.Status != LoadResult.Successful) { fail(draft.Status, draft.Reason); yield break; }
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
                        fail(draft.Status == LoadResult.Successful ? LoadResult.Error : draft.Status, ex.Message);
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
        if (Parallel(draft.Actions.Count + draft.Decorations.Count) && RowsAreStock())
        {
            twins = new();
            var work = Task.Run(() => DecodeRows(draft, decoded, token));
            while (!work.IsCompleted) yield return null;
            work.GetAwaiter().GetResult();
            watch.Restart();
        }
        unbuilt = new();
        foreach (var (rows, sources, values, copies, tags) in decoded)
        {
            for (int i = 0; i < values.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = rows[i];
                bool decoration = rows == draft.Decorations;
                var raw = sources[i] ?? (row.Length == 0 ? null : draft.Source(row));
                var e = values[i] ?? (raw == null ? null : decoder.Decode(draft, row, raw));
                if (e != null)
                {
                    if (e.info == null || e.eventType != e.info.type ||
                        (row.TypeId == -1 ? Enum.IsDefined(typeof(E), e.eventType) : e.eventType != (E)row.TypeId))
                        throw new FormatException("Unknown event type");
                    if (!e.info.taroDLCCheck)
                    {
                        draft.Status = LoadResult.TaroDLCRequired;
                        throw new FormatException("Required DLC missing");
                    }
                    if (decoration && !e.IsDecoration) throw new FormatException("Invalid decoration");
                    if (!decoration && (uint)e.floor >= draft.LogicalFloorCount) continue;
                    decoration |= e.IsDecoration;
                    if (draft.Version <= 16) raw = MigrateRow(e, raw, draft.Version);
                }
                bool later = e != null && ReferenceEquals(copies[i], e);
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
                if (watch.ElapsedMilliseconds >= 12) { yield return null; watch.Restart(); }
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

    private static bool Parallel(int count) => count >= 4096 && Environment.ProcessorCount > 2;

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

    // Leaves a row null when it needs the main thread or fails there, so the order of effects and errors stays the same.
    private static void DecodeRows(ChartDraft draft, Decoded[] decoded, CancellationToken token)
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
                    sources[i] = draft.Source(row);
                    // Pauses pair with the migrated timing. Repeated positions copy the previous one.
                    if ((E)row.TypeId is E.Pause or E.FreeRoam or E.PositionTrack) continue;
                    // MigrateRow rewrites the rows of version 7 and leaves the moves of every other version alone.
                    if (row.TypeId == (int)E.MoveDecorations && draft.Version != 7 &&
                        (values[i] = readers.Value.Outline(sources[i], row.TypeId, out tags[i])) != null) continue;
                    if ((values[i] = readers.Value.Read(sources[i], row.TypeId)) != null)
                    {
                        // The game gets the decoded decoration itself, and the document decodes its own when it needs one.
                        if (rows == draft.Decorations && values[i].IsDecoration) copies[i] = Private(values[i]);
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
        value is not (null or string or int or float or bool or Enum or Vector2 or Tuple<int, TileRelativeTo>);

    // Fields missing from the row hold the default object of their type.
    private static LevelEvent Private(LevelEvent e)
    {
        List<KeyValuePair<string, object>> shared = null;
        foreach (var pair in e.GetData())
            if (Shared(pair.Value)) (shared ??= new()).Add(pair);
        if (shared != null) foreach (var pair in shared) e[pair.Key] = Deep(pair.Value);
        return e;
    }

    private static bool InFacade(LevelEvent e) => e.info.isActive &&
        (EventRouteTable.Route(e.eventType) != VirtualEventRoute.Data || e.IsDecoration ||
         e.eventType is E.SetHitsound or E.SetHoldSound or E.ColorTrack or E.ChangeTrack || e.ContainsKey("bgImage"));

    private LevelEvent[] Copies(List<Item> rows)
    {
        var copies = new LevelEvent[rows.Count];
        var copier = EventData.Copier();
        void Copy(int first, int end)
        {
            for (int i = first; i < end; i++)
            {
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

    private void PublishFacade(State state, bool actions, bool decorations, bool settings)
    {
        if (settings)
        {
            // Inspector controls can retain a settings reference across commits and history moves.
            var targets = Facade.settings;
            for (int i = 0; i < targets.Length; i++) Restore(targets[i], Clone(state.Settings[i]));
        }
        if (actions)
        {
            var events = new EventsArray<LevelEvent>();
            var rows = new List<Item>();
            for (int i = 0; i < state.Pages.Count; i++)
                foreach (var row in state.Pages[i].Rows)
                    if (row.Outline is { } e && InFacade(e))
                        rows.Add(row.At(state.First[i] + row.Floor));
            events.AddRange(Copies(rows));
            Facade.levelEvents = events;
        }
        if (decorations)
        {
            var vector = new DecorationsArray<LevelEvent>();
            // DecorationsArray.Add notifies the installed scene, even while preparing a candidate.
            List<LevelEvent> entries = vector;
            entries.AddRange(Copies(state.Decorations.FindAll(row => row.Later?.InGame ?? row.Value.info.isActive)));
            Facade.decorations = vector;
        }
    }
}
