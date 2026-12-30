using System;
using System.Collections.Generic;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal static class FloorCompiler
{
    internal sealed class Decoder
    {
        private readonly bool reuse = RenderGuard.Exclusive(AccessTools.Constructor(typeof(LevelEvent), new[] { typeof(Dictionary<string, object>) })) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "Decode")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "FixDefaultValues")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(LevelEvent), "Copy"));
        private EventRowReader reader;
        private LevelEvent position;
        private ReadOnlyMemory<byte> previous;
        internal readonly Queue<LevelEvent> Timing = new();
        private LevelData level;

        internal LevelData Settings(ChartDraft draft, out LoadResult status)
        {
            // Let the installed game migrate timing. Only v9–16 charts with a pause or
            // region need the boxed path and the temporary stock floor calculation.
            var actions = new List<object>();
            var angles = new List<object>();
            bool migrate = draft.Version is >= 9 and <= 16 &&
                draft.Actions.Exists(r => (E)r.TypeId is E.Pause or E.FreeRoam);
            if (migrate)
            {
                if (draft.LegacyPath == null)
                {
                    angles.Capacity = draft.Angles.Length;
                    foreach (float angle in draft.Angles) angles.Add(angle);
                }
                // Only Pause consumes direction. Fold a long run of simple Twirls into
                // at most one parity change per pause instead of allocating one event per tile.
                var pauses = new SortedSet<int>();
                foreach (var row in draft.Actions)
                    if ((E)row.TypeId == E.Pause && (uint)row.Floor < draft.LogicalFloorCount) pauses.Add(row.Floor);
                int next = 1;
                foreach (int floor in pauses)
                {
                    bool flip = false;
                    while (next <= floor) flip ^= VirtualRegionRecord.Contains(draft.TwirlBits, next++);
                    if (flip) actions.Add(new Dictionary<string, object> { ["floor"] = floor, ["eventType"] = "Twirl" });
                }
                foreach (var row in draft.Actions)
                {
                    if ((E)row.TypeId is not (E.Twirl or E.MultiPlanet or E.Hold or E.Pause or E.FreeRoam)) continue;
                    actions.Add(row.Length == 0
                        ? new Dictionary<string, object> { ["floor"] = row.Floor, ["eventType"] = "Twirl" }
                        : draft.Decode(row));
                }
            }
            level = new LevelData();
            // Stock Enum.Parse rejects legacy "none". Let the player's missing-field default apply.
            if (draft.Version < 19 && draft.Settings.TryGetValue("defaultBGShapeType", out var shape) &&
                shape as string == "none")
                draft.Settings.Remove("defaultBGShapeType");
            var chart = new Dictionary<string, object>
            {
                ["settings"] = draft.Settings, ["angleData"] = angles, ["actions"] = actions
            };
            if (migrate && draft.LegacyPath != null) chart["pathData"] = draft.LegacyPath;
            level.Decode(chart, out status);
            if (status != LoadResult.Successful) return null;
            foreach (var e in level.levelEvents)
                if (e.eventType is E.Pause or E.FreeRoam) Timing.Enqueue(e);
            level.levelEvents = new();
            level.angleData = new();
            level.pathData = "";
            level.isOldLevel = false;
            return level;
        }

        private LevelEvent Read(ChartDraft draft, ActionRef row)
        {
            var fields = draft.Decode(row);
            // The stock component migration reads the current game's version and zoom.
            var game = scnGame.instance;
            if (ReferenceEquals(game, null) || !fields.ContainsKey("components")) return new LevelEvent(fields);
            var previousLevel = game.levelData;
            try { game.levelData = level; return new LevelEvent(fields); }
            finally { game.levelData = previousLevel; }
        }

        // Compare every byte after the initial floor; row.Floor already reflects the last key.
        internal LevelEvent Decode(ChartDraft draft, ActionRef row, byte[] raw = null, bool consumePosition = false)
        {
            if ((E)row.TypeId is E.Pause or E.FreeRoam && Timing.Count > 0 &&
                Timing.Peek().floor == row.Floor && Timing.Peek().eventType == (E)row.TypeId)
                return Timing.Dequeue();
            if (!reuse || row.TypeId != (int)E.PositionTrack) return Read(draft, row);
            int start = 0;
            var text = raw != null ? raw.AsSpan() : (raw = draft.Record(row, out start)).AsSpan(start, row.Length);
            int p = text.IndexOf((byte)'"');
            if (p < 0 || text.Length - p < 7 || text[p + 1] != 'f' || text[p + 2] != 'l' ||
                text[p + 3] != 'o' || text[p + 4] != 'o' || text[p + 5] != 'r' || text[p + 6] != '"')
                return Read(draft, row);
            int tail = text.Slice(p + 7).IndexOf((byte)',');
            if (tail < 0) return Read(draft, row);
            text = text.Slice(p + 7 + tail);
            if (position != null && text.SequenceEqual(previous.Span))
            {
                // Standalone Add immediately packs this data-only row into a Position.
                // Editor and facade events must still own distinct dictionaries.
                var copy = consumePosition && position.eventType == E.PositionTrack && !position.IsDecoration &&
                    EventRouteTable.Route(E.PositionTrack) == VirtualEventRoute.Data && !position.ContainsKey("bgImage")
                    ? position : position.Copy();
                copy.floor = row.Floor;
                return copy;
            }
            var value = draft.Version == 7 ? null : (reader ??= new()).Read(raw, start, row.Length, row.TypeId);
            value ??= Read(draft, row);
            if (value.info?.GetType() != typeof(LevelEventInfo) || value.info.name != "PositionTrack" ||
                !value.info.taroDLCCheck) return value;
            foreach (var item in value.GetData().Values)
                if (item is not (null or float or int or bool or string or Vector2 or Tuple<int, TileRelativeTo>))
                    return value;
            position = value;
            previous = raw.AsMemory(start + p + 7 + tail, text.Length);
            return value;
        }
    }

    internal static VirtualFloorStore Bind(ChartDraft draft, LevelData target, out LoadResult status)
    {
        status = draft.Status;
        if (draft.UseStock || status != LoadResult.Successful) return null;
        VirtualFloorStore store = null;
        bool committed = false;
        FastJsonAndDecodeModule.EnterDecode(out var prior);
        try
        {
            // Keep failed dependency checks and DLC refusals from mutating the live LevelData.
            var decoder = new Decoder();
            var level = decoder.Settings(draft, out status);
            if (level == null) return null;
            if (draft.TwirlCount > 0)
            {
                var sample = new LevelEvent(new Dictionary<string, object> { ["eventType"] = "Twirl", ["floor"] = 0 });
                if (!sample.info.taroDLCCheck) { status = LoadResult.TaroDLCRequired; return null; }
                if (!sample.info.isActive || !sample.active || sample.IsDecoration || sample.eventType != E.Twirl)
                    throw new FormatException("Unexpected Twirl schema");
            }
            store = new VirtualFloorStore(draft);
            store.SetDefaults(level);
            level.decorations.Capacity = draft.Decorations.Count;
            int rows = 0;
            var ready = EditorDocument.DecodeRows(draft);
            foreach (var row in draft.Actions)
            {
                // The image workers run out of memory to fill while this thread is busy.
                if ((rows & 255) == 0) TexturePrefetch.PumpFrame(false);
                var e = ready?.Actions[rows] ?? decoder.Decode(draft, row, consumePosition: true);
                rows++;
                if (e.info == null) throw new FormatException("Unregistered chart action");
                if (!e.info.taroDLCCheck) { status = LoadResult.TaroDLCRequired; return null; }
                if (!e.info.isActive || (uint)e.floor >= store.Count) continue;
                if (e.IsDecoration) { level.decorations.Add(e); continue; }
                store.Add(e, row.Ordinal);
                if (EventRouteTable.Route(e.eventType) != VirtualEventRoute.Data ||
                    e.eventType is E.SetHitsound or E.SetHoldSound or E.ColorTrack or E.ChangeTrack ||
                    e.ContainsKey("bgImage")) level.levelEvents.Add(e);
            }
            foreach (var pause in decoder.Timing) store.Add(pause, int.MaxValue);
            rows = 0;
            foreach (var row in draft.Decorations)
            {
                if ((rows & 255) == 0) TexturePrefetch.PumpFrame(false);
                var e = ready?.Decorations[rows] ?? decoder.Decode(draft, row);
                rows++;
                if (e.info == null) throw new FormatException("Unregistered decoration");
                if (e.info.isActive) level.decorations.Add(e);
            }
            foreach (var decoration in level.decorations)
                if (decoration.active && decoration.Get<HitboxType>("hitbox") != HitboxType.None)
                    store.AddHitboxTags(decoration.GetString("hitboxEventTag"));
            store.Seal();
            target.pathData = "";
            target.angleData = new List<float>();
            target.version = draft.Version;
            target.isOldLevel = false;
            target.legacyFlash = level.legacyFlash;
            target.legacyCamRelativeTo = level.legacyCamRelativeTo;
            target.legacyTween = level.legacyTween;
            target.disableV15Features = level.disableV15Features;
            target.levelSettings = level.levelSettings;
            target.songSettings = level.songSettings;
            target.trackSettings = level.trackSettings;
            target.backgroundSettings = level.backgroundSettings;
            target.cameraSettings = level.cameraSettings;
            target.miscSettings = level.miscSettings;
            target.eventSettings = level.eventSettings;
            target.decorationSettings = level.decorationSettings;
            target.decorations = level.decorations;
            target.levelEvents = level.levelEvents;
            LevelData.shouldTryMigrate = committed = true;
            status = LoadResult.Successful;
            return store;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or KeyNotFoundException or
            InvalidCastException or OverflowException)
        {
            draft.UseStock = true;
            draft.Reason = ex.Message;
            status = LoadResult.Error;
            return null;
        }
        finally
        {
            FastJsonAndDecodeModule.LeaveDecode(prior);
            draft.Status = status;
            if (!committed) store?.Dispose();
        }
    }
}

internal sealed partial class VirtualFloorStore
{
    // The mutable command timeline, range activation logs and cursors belong to an
    // attempt. Keep the compiled initial ordering separate from Seek/ImportTiming.
    private sealed class ProgramIndex
    {
        internal EditorClock Clock;
        internal long Revision;
        internal E Filter;
        internal bool CameraLow, Manager;
        internal HashSet<string> Tags;
        internal VirtualEvent[] Commands;
        internal int[] Prep, Timed;
        internal Dictionary<(int, VirtualPhase), List<int>> Buckets;
        internal Dictionary<int, List<long>> Inputs;
        internal int[] HitboxCommands;
        internal int Sources;
        internal double[] Times, Beats;
        internal float[] Speeds;
        internal SourceStamp[] Stamps;
    }

    internal readonly struct SourceStamp
    {
        private readonly LevelEvent source;
        private readonly int floor;
        private readonly E type;
        private readonly bool active, visible, locked;
        private readonly Dictionary<string, object> data;
        private readonly Dictionary<string, bool> disabled;
        private readonly int values, switches;

        internal SourceStamp(LevelEvent e)
        {
            source = e; floor = e.floor; type = e.eventType;
            active = e.active; visible = e.visible; locked = e.locked;
            data = e.GetData(); disabled = e.disabled;
            // A table counts its writes, so an edit shows even when the number of fields is unchanged.
            values = EventData.Works ? EventData.Version(data) : 0;
            switches = EventData.Works ? EventData.Version(disabled) : 0;
        }

        internal bool Matches(LevelEvent e) =>
            EventData.Works && ReferenceEquals(source, e) && e.floor == floor && e.eventType == type &&
            e.active == active && e.visible == visible && e.locked == locked &&
            data == e.GetData() && disabled == e.disabled &&
            EventData.Version(data) == values && EventData.Version(disabled) == switches;
    }

    private ProgramIndex indexCache;
    // Identifies the compiled commands across restores. Null when they were not saved.
    internal object Program { get; private set; }

    internal void SaveProgram(long revision, EditorClock clock, E filter)
    {
        indexCache = null;
        if (commands.Count is < 4096 or > 250000 || sources.Count > 250000 || Count > 250000) return;
        var cache = new ProgramIndex
        {
            Clock = clock, Revision = revision, Filter = filter, Manager = hasManager, CameraLow = cameraLow,
            Tags = new(hitboxTags), Commands = commands.ToArray(), Prep = prep.ToArray(), Timed = timed.ToArray(),
            Buckets = new(buckets), Inputs = new(inputs),
            HitboxCommands = new int[hitboxCommands.Count], Sources = sources.Count,
            Times = (double[])entryTime.Clone(), Beats = (double[])entryBeat.Clone(), Speeds = (float[])speed.Clone()
        };
        hitboxCommands.CopyTo(cache.HitboxCommands);
        // Standalone sources are exposed during loading. Editor projections use fresh
        // copies of authoritative revision-owned rows, never the previous attempt's events.
        if (revision < 0)
        {
            cache.Stamps = new SourceStamp[sources.Count];
            for (int i = 0; i < sources.Count; i++) cache.Stamps[i] = new SourceStamp(sources[i]);
        }
        indexCache = cache;
        Program = cache;
    }

    // The program that another store compiled from the same rows. RestoreProgram compares everything else that it depends on.
    internal void TakeProgram(VirtualFloorStore other)
    {
        if (other.indexCache != null) indexCache = other.indexCache;
    }

    internal bool RestoreProgram(long revision, EditorClock clock, E filter)
    {
        var cache = indexCache;
        if (revision < 0) indexCache = null;
        if (cache == null || cache.Revision != revision || !clock.Equals(cache.Clock) || cache.Filter != filter ||
            commands.Count != 0 || cache.Sources != sources.Count || hasManager != cache.Manager ||
            cameraLow != cache.CameraLow || !cache.Tags.SetEquals(hitboxTags) ||
            !entryTime.AsSpan().SequenceEqual(cache.Times) || !entryBeat.AsSpan().SequenceEqual(cache.Beats) ||
            !speed.AsSpan().SequenceEqual(cache.Speeds)) return false;
        if (cache.Stamps != null)
            for (int i = 0; i < sources.Count; i++) if (!cache.Stamps[i].Matches(sources[i])) return false;
        Program = cache;
        commands.AddRange(cache.Commands);
        prep.AddRange(cache.Prep);
        timed.AddRange(cache.Timed);
        ordered = true;
        foreach (var pair in cache.Buckets) buckets.Add(pair.Key, pair.Value);
        foreach (var pair in cache.Inputs) inputs.Add(pair.Key, pair.Value);
        hitboxCommands.UnionWith(cache.HitboxCommands);
        foreach (var item in cache.Commands) if (item.ConditionalMask != 0) flags[item.FloorId] |= Conditional;
        IndexRanges();
        return true;
    }

    private struct Row
    {
        internal int Id, Ordinal, Index;
        internal E Type;
    }

    private struct Position
    {
        internal int Reference, Mask;
        internal Vector2 Offset;
        internal float Scale, Opacity, Rotation;
        internal bool Stick, Local;
    }

    private readonly List<LevelEvent> sources = new();
    internal void AddHitboxTags(string tags)
    {
        var tokens = (tags ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) hitboxTags.Add("NO TAG");
        else hitboxTags.UnionWith(tokens);
    }
    private readonly List<Row> rows = new();
    private readonly List<Position> positions = new();
    private readonly Dictionary<int, Vector2> earlier = new();
    private readonly Dictionary<string, int> textureIds = new(StringComparer.Ordinal);
    private readonly List<string> textures = new();
    internal IReadOnlyList<string> Textures => textures;
    internal int SourceCount => sources.Count;
    internal LevelEvent Materialize(int sourceId) => sourceId == -1 ? null : sources[sourceId];
    private int Texture(string path)
    {
        if (string.IsNullOrEmpty(path)) return -1;
        if (!textureIds.TryGetValue(path, out int id))
        {
            textureIds.Add(path, id = textures.Count);
            textures.Add(path);
        }
        return id;
    }

    private static bool Enabled(LevelEvent e, string key) =>
        e.ContainsKey(key) && (!e.disabled.TryGetValue(key, out bool disabled) || !disabled);

    private int Relative(Tuple<int, TileRelativeTo> tile, int host)
    {
        if (tile == null) return host;
        long id = tile.Item2 switch
        {
            TileRelativeTo.ThisTile => (long)host + tile.Item1,
            TileRelativeTo.Start => tile.Item1,
            TileRelativeTo.End => Count - 1L + tile.Item1,
            _ => 0
        };
        return (int)Math.Max(0, Math.Min(Count - 1, id));
    }

    internal void Add(LevelEvent e, int ordinal)
    {
        int id = e.floor;
        if ((uint)id >= Count) throw new ArgumentOutOfRangeException(nameof(e));
        var row = new Row { Id = id, Ordinal = ordinal, Type = e.eventType };
        if (e.eventType == E.Twirl)
        {
            if (!e.active) return;
            twirl[id >> 6] ^= 1UL << id;
            flags[id] |= Swirl;
        }
        else if (e.eventType == E.PositionTrack)
        {
            if (!e.active) return;
            row.Index = positions.Count;
            int reference = Relative(e.GetTile("relativeTo"), id);
            if (reference < id && rawX == null) earlier[reference] = default;
            positions.Add(new Position
            {
                Reference = reference, Offset = e.Get<Vector2>("positionOffset"),
                Local = e.GetBool("justThisTile"), Stick = e.GetBool("stickToFloors"),
                Scale = e.GetFloat("scale") / 100f, Opacity = e.GetFloat("opacity") / 100f,
                Rotation = e.GetFloat("rotation"),
                Mask = !editing && e.GetBool("editorOnly") ? 0 :
                    (Enabled(e, "positionOffset") ? 1 : 0) | (Enabled(e, "scale") ? 2 : 0) |
                    (Enabled(e, "opacity") ? 4 : 0) | (Enabled(e, "rotation") ? 8 : 0) |
                    (Enabled(e, "stickToFloors") ? 16 : 0)
            });
        }
        else
        {
            row.Index = sources.Count;
            sources.Add(e);
        }
        rows.Add(row);
    }

    internal void Seal()
    {
        // Charts list their events by floor, after the twirls and before the migrated pauses. Merge those few parts.
        for (int i = 1, merges = 0; i < rows.Count; i++)
        {
            if (Order(rows[i - 1], rows[i]) <= 0) continue;
            if (++merges > 3) { rows.Sort(Order); return; }
            var head = rows.GetRange(0, i);
            int end = i + 1, next = i, to = 0;
            while (end < rows.Count && Order(rows[end - 1], rows[end]) <= 0) end++;
            for (int a = 0; a < head.Count;)
                rows[to++] = next < end && Order(rows[next], head[a]) < 0 ? rows[next++] : head[a++];
            i = end - 1;
        }
    }

    // Pauses that the version migration adds share one ordinal. The index keeps them in chart order.
    private static int Order(Row a, Row b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) :
        a.Ordinal != b.Ordinal ? a.Ordinal.CompareTo(b.Ordinal) : a.Index.CompareTo(b.Index);

    private void ApplyPosition(in Position p, int id, ref Vector2 carry, ref Vector2 local,
        ref Appearance persistent, ref Appearance current)
    {
        if ((p.Mask & 1) != 0)
        {
            local += p.Offset * tileSize;
            int r = p.Reference;
            if (r != id)
            {
                var raw = rawX != null ? new Vector2(rawX[r], rawY[r]) :
                    r < id ? earlier[r] : new Vector2(x[r], y[r]);
                if (r < id) raw += new Vector2(offsetX[r], offsetY[r]);
                local += raw - (new Vector2(x[id], y[id]) + carry);
            }
            if (!p.Local) carry = local;
        }
        if ((p.Mask & 2) != 0) { current.Scale = p.Scale; if (!p.Local) persistent.Scale = p.Scale; }
        if ((p.Mask & 4) != 0) { current.Opacity = p.Opacity; if (!p.Local) persistent.Opacity = p.Opacity; }
        if ((p.Mask & 8) != 0) { current.Rotation = p.Rotation; if (!p.Local) persistent.Rotation = p.Rotation; }
        if ((p.Mask & 16) != 0) { current.Stick = p.Stick; if (!p.Local) persistent.Stick = p.Stick; }
    }
}
