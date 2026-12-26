using System.Collections.Generic;
using ADOFAI;
using UnityEngine;

namespace Potato;

internal sealed partial class DecoStore
{
    // A native lookup affects every slot reachable through subsequent depth moves.
    // Only explicit native requests and invalidated assets can retire a component.
    private sealed class Group
    {
        internal bool Required;
        internal int Barrier = -1;
    }

    private Group[] groups;
    internal Dictionary<int, HashSet<int>> Slots { get; private set; }
    internal int Publications { get; private set; }

    internal static long MemberKey(int id, int slot) => ((long)slot << 32) | (uint)id;

    private int[] ties;

    // Unity orders equal depths by the low 12 bits of the material instance ID, lowest first. IDs count
    // down as stock creates the rows: 76 per image row, 40 per text row, 36 per particle row, 652 per tile,
    // 644 per planet and 4 per new image file.
    // Stock's first ID changes with each session and reload, so 4094 is a fixed choice, not a measured one.
    // The prefab creates a blended row's material before its image loads, 2 below a normal row's place, and the row uses 74.
    internal int[] Ties => ties ??= RankTies();

    private int[] RankTies()
    {
        var keys = new int[Count];
        var files = new HashSet<string>(System.StringComparer.Ordinal);
        int offset = 0;
        for (int id = 0; id < Count; id++)
        {
            var e = states[id].Source;
            var type = e?.eventType;
            bool image = type == LevelEventType.AddDecoration, particle = type == LevelEventType.AddParticle;
            bool blend = image && e.ContainsKey("blendMode") && BlendModeField.Get<DecorationBlendMode>(e) != DecorationBlendMode.None;
            if (blend && id == 0) offset = 2;
            if (blend) keys[id] = (4096 - offset) & 4095;
            if ((image || particle) && DecorationImageField.Get<string>(e) is { Length: > 0 } file && files.Add(file) && (blend || id != 0)) offset += 4;
            if (!blend) keys[id] = (4094 - offset) & 4095;
            offset += blend ? 74 : image ? 76 : particle ? 36 : type == LevelEventType.AddText ? 40 :
                type != LevelEventType.AddObject ? 0 : ObjectTypeField.Get<ObjectDecorationType>(e) == ObjectDecorationType.Planet ? 644 : 652;
        }
        return keys;
    }

    // The lowest key is on top. Unity draws the blended rows of a depth after all normal ones, whatever their IDs are.
    // shortcut: on equal 12 bits the later row wins in stock, until it is re-enabled. Only blended rows follow that,
    // because Release43 pins the earlier row for normal ones. Use ~id for every row once that test changes.
    internal long TopKey(int id)
    {
        bool blend = states[id].Blend != DecorationBlendMode.None;
        return (blend ? 0 : 1L << 44) | (4095L - Ties[id]) << 32 | (uint)(blend ? ~id : id);
    }

    private readonly struct Interval
    {
        internal readonly int Id;
        internal readonly double Start, End;
        internal Interval(int id, double start, double end) => (Id, Start, End) = (id, start, end);
    }

    // Full-quality scheduled moves run in start-time order during playback and scrub.
    // Keep easing and interrupted lanes potentially drawable through the latest
    // possible completion. Equal-time boundaries overlap, independent of tie order.
    private Dictionary<int, List<Interval>> Windows(Manifest manifest, bool[] inert, bool[] blended, HashSet<int> crowded)
    {
        if (manifest.Timeline.Count == 0 || manager is not null && (Persistence.forceVisualSettings || GCS.practiceMode)) return null;
        bool mixed = false;
        for (int i = 0; i < Count; i++) if (!inert[i] && Reasons[i] != Reject.None) { mixed = true; break; }
        if (!mixed) return null;
        var windows = new Dictionary<int, List<Interval>>();
        var slot = new int[Count];
        var start = new double[Count];
        var zero = new double[Count];
        var clear = new double[Count];
        const double Never = double.PositiveInfinity;
        // A seek just before the unscaled end can restart the entire tween.
        // Use this tighter bound only at ordinary, fixed 1x pitch.
        bool normal = scnGame.instance?.levelData?.pitch == 100 &&
            (manager is null || !GCS.speedTrialMode && GCS.currentSpeedTrial == 1 &&
                (!ADOBase.isLevelEditor || ADOBase.editor.playbackSpeed == 1));
        var unknown = new bool[Count];
        for (int id = 0; id < Count; id++)
        {
            var e = states[id].Source;
            unknown[id] = Reasons[id] != Reject.None;
            slot[id] = Slot(DepthField.Get<int>(e));
            start[id] = double.NegativeInfinity;
            var size = ScaleField.Get<Vector2>(e);
            zero[id] = size.x == 0 || size.y == 0 ? start[id] : Never;
            clear[id] = OpacityField.Get<float>(e) == 0 ? start[id] : Never;
        }
        void Add(int id, int key, double from, double to)
        {
            if (inert[id]) return;
            if (blended[id] && !crowded.Contains(key)) key |= BlendSlot;
            if (!windows.TryGetValue(key, out var list)) windows.Add(key, list = new());
            list.Add(new Interval(id, from, to));
        }
        void End(int id, double time)
        {
            double end = System.Math.Min(time, System.Math.Min(zero[id], clear[id]));
            if (start[id] < end) Add(id, slot[id], start[id], end);
        }
        int budget = 1_000_000;
        foreach (var (time, floor, _, source, duration) in manifest.Timeline)
        {
            var (e, native, depth) = manifest.Entries[source];
            bool scale = ScaleField.Used(e), opacity = OpacityField.Used(e);
            if (!scale && !opacity && !depth.HasValue) continue;
            double complete = duration == 0 ? time : normal && duration > 0 ? time + duration * 2.001 + .01 : Never;
            var size = ScaleField.Get<Vector2>(e);
            bool hidden = size.x == 0 || size.y == 0;
            bool transparent = OpacityField.Get<float>(e) == 0;
            bool uncertain = native || floor == 0 || time <= 0 || e.GetBool("minVfxOnly");
            var ids = Resolve(TagField.Get<string>(e));
            if ((budget -= ids.Length) < 0) return null;
            foreach (int id in ids)
            {
                if (unknown[id]) continue;
                if (uncertain) { unknown[id] = true; continue; }
                var next = depth.HasValue ? Slot(depth.Value) : slot[id];
                End(id, time);
                if (scale) zero[id] = hidden ? complete : Never;
                if (opacity) clear[id] = transparent ? (clear[id] <= time ? time : complete) : Never;
                slot[id] = next;
                start[id] = time;
            }
        }
        for (int id = 0; id < Count; id++) if (!unknown[id]) End(id, double.PositiveInfinity);
        foreach (var pair in Slots)
            foreach (int id in pair.Value)
                if (unknown[id]) Add(id, pair.Key, double.NegativeInfinity, double.PositiveInfinity);
        return windows;
    }

    // Beyond the bits of Slot.
    private const int BlendSlot = 1 << 17;

    // Unity copies the screen before the images and objects of a depth and draws the blended rows after them,
    // so blended rows do not tie with those. A planet brings its own particles, so they tie at its depth.
    // The particle rows of old charts are inert here: ParticleOrder draws them before all of these.
    private HashSet<int> Crowded(bool[] inert, bool[] blended)
    {
        var crowded = new HashSet<int>();
        foreach (var slot in Slots)
        {
            foreach (int id in slot.Value)
            {
                if (inert[id] || blended[id]) continue;
                var e = states[id].Source;
                if (e.eventType != LevelEventType.AddObject || ObjectTypeField.Get<ObjectDecorationType>(e) != ObjectDecorationType.Planet) continue;
                crowded.Add(slot.Key);
                break;
            }
        }
        return crowded;
    }

    private void Connect(bool[] inert, bool[] blended, bool[] independentScale, HashSet<long> drawable, Manifest manifest)
    {
        var parent = new int[Count];
        for (int i = 0; i < Count; i++) parent[i] = i;
        int Root(int id)
        {
            while (parent[id] != id) id = parent[id] = parent[parent[id]];
            return id;
        }
        var crowded = Crowded(inert, blended);
        var windows = Windows(manifest, inert, blended, crowded);
        if (windows != null)
        {
            foreach (var list in windows.Values)
            {
                list.Sort((a, b) => a.Start.CompareTo(b.Start));
                var last = list[0];
                for (int i = 1; i < list.Count; i++)
                {
                    var next = list[i];
                    if (next.Start <= last.End) parent[Root(next.Id)] = Root(last.Id);
                    if (next.End > last.End) last = next;
                }
            }
        }
        else foreach (var slot in Slots)
        {
            int normal = -1, last = -1;
            foreach (int id in slot.Value)
            {
                if (inert[id]) continue;
                // Every entrance sets both scale lanes to zero immediately. No writer
                // can restore either lane without simultaneously leaving this slot.
                if (Reasons[id] == Reject.None && !independentScale[id] &&
                    !drawable.Contains(MemberKey(id, slot.Key))) continue;
                ref int first = ref blended[id] && !crowded.Contains(slot.Key) ? ref last : ref normal;
                if (first < 0) first = id;
                else parent[Root(id)] = Root(first);
            }
        }
        groups = new Group[Count];
        for (int id = 0; id < Count; id++)
            if (!inert[id]) groups[id] = groups[Root(id)] ??= new Group();
    }

    internal bool[] CloseSlots()
    {
        var eligible = new bool[Count];
        for (int id = 0; id < Count; id++)
            if (Reasons[id] != Reject.None && groups[id] is { Barrier: -1 } group) group.Barrier = id;
        for (int id = 0; id < Count; id++)
        {
            if (Reasons[id] != Reject.None) continue;
            if (groups[id] is { Barrier: >= 0 } group) RejectRow(id, Reject.MixedSlot, group.Barrier);
            else eligible[id] = true;
        }
        return eligible;
    }

    private void PublishGroups(bool replay = true)
    {
        HashSet<string> changed = null;
        for (int id = 0; id < Count; id++)
        {
            var group = groups[id];
            if (group == null || !group.Required || states[id].Native is not null) continue;
            groups[id] = null;
            var native = CreateNative(id, replay, true);
            RejectRow(id, replay ? Reject.Lookup : Reject.Reload);
            Publications++;
            (changed ??= new HashSet<string>()).UnionWith(native.tags);
        }
        if (changed == null) return;
        // Repeated middle inserts would be quadratic.
        var all = manager.allDecorations;
        all.Clear();
        for (int id = 0; id < Count; id++)
            if (states[id].Native is { } d)
            {
                d.pivotTrans.SetSiblingIndex(all.Count);
                all.Add(d);
            }
        foreach (var tag in changed)
        {
            var list = manager.taggedDecorations[tag];
            list.Clear();
            foreach (int id in tags[tag])
                if (states[id].Native is not null) list.Add(states[id].Native);
        }
        CheckOrder();
    }
}
