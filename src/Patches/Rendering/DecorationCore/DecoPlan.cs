using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ADOFAI;

namespace Potato;

internal sealed partial class DecoStore
{
    // Set on a worker that classifies ahead of Play. It may not ask Unity.
    [ThreadStatic] private static Plan.Inputs? given;

    // Finds the plan of the next play on another thread while the editor is idle. The worker reads only the document's own rows,
    // because the game may write to its copies. The main thread compares the two. Play checks the plan like that of an earlier play.
    internal sealed class Ahead
    {
        private List<EditorDocument.Item> rows;
        private LevelEvent[] live;
        private VirtualFloorStore.SourceStamp[] stamps;
        private int compared;
        private bool different;
        private Plan.Inputs inputs;
        private scrDecorationManager manager;
        private bool interleave, kit;
        private object program;
        private Plan plan;
        private List<int> active;

        // Null when Play would not classify this chart either.
        internal static Ahead Begin(scnGame game, List<EditorDocument.Item> rows)
        {
            if (Current == null || !ReferenceEquals(Current.manager, game.decManager) || !EventData.Works || !Admits(game) ||
                ADOBase.levelIsMikoSkip || rows.Count == 0 || rows.Count != game.decorations.Count) return null;
            var kit = FloorObjectKit.Create(game.decManager);
            kit?.Dispose();
            return new Ahead
            {
                rows = rows, live = game.decorations.ToArray(), stamps = new VirtualFloorStore.SourceStamp[rows.Count],
                manager = game.decManager, inputs = new(game.decManager), interleave = Main.Settings.InterleaveNativeImages, kit = kit != null
            };
        }

        // On the main thread, a few rows per frame. A stamp shows every later edit.
        internal void Compare(double milliseconds)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!different && compared < live.Length)
            {
                var (e, row) = (live[compared], rows[compared]);
                if (!EditorView.Same(e, row.Value.floor == row.Floor ? row.Value : row.Copy(row.Floor))) different = true;
                else stamps[compared++] = new(e);
                if ((compared & 15) == 0 && watch.Elapsed.TotalMilliseconds >= milliseconds) return;
            }
        }

        internal void Classify(VirtualFloorStore floors, System.Threading.CancellationToken token)
        {
            if (floors.Program == null) return;
            var events = new List<LevelEvent>(rows.Count);
            var ids = new List<int>(rows.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                var e = rows[i].Value;
                if (!e.active) continue;
                events.Add(e.floor == rows[i].Floor ? e : rows[i].Copy(rows[i].Floor));
                ids.Add(i);
            }
            if (ids.Count == 0) return;
            given = inputs;
            try
            {
                CapturePreflight(floors);
                if (Restrictions(floors).Script) return;
                token.ThrowIfCancellationRequested();
                var store = new DecoStore(ids.Count) { manager = manager };
                for (int id = 0; id < ids.Count; id++) store.Add(id, events[id]);
                var eligible = store.Classify(floors, false, interleave, kit);
                // Read here, because another thread may not read the game's events.
                _ = store.Ties;
                // From here on the rows only stand for the game's events.
                store.sources.Clear();
                for (int id = 0; id < ids.Count; id++) store.sources.TryAdd(store.states[id].Source = live[ids[id]], id);
                plan = Plan.Create(store, eligible, inputs, kit, null);
                active = ids;
                program = floors.Program;
            }
            finally
            {
                given = null;
                manifests.Remove(floors);
            }
        }

        // Without a plan there is nothing to compare for.
        internal bool Ready => plan == null || different || compared == live.Length;

        internal void Keep()
        {
            if (plan == null) return;
            Compare(double.PositiveInfinity);
            if (different) return;
            plan.Stamp(active.ConvertAll(i => stamps[i]).ToArray());
            Plan.Keep(program, plan);
        }
    }

    // What Classify found for one compiled program. Every return to edit replaces the store, so the next play of the same chart
    // starts from this instead of reading all events again. Images are not part of it: Prepare loads and checks them each time.
    private sealed class Plan
    {
        [Flags]
        private enum Row : byte { External = 1, CanSwap = 2, Position = 4, Rotation = 8, Scale = 16 }

        // Everything besides the events and the program that Classify reads.
        internal readonly struct Inputs : IEquatable<Inputs>
        {
            private readonly (scrDecorationManager, bool, bool, bool, bool, bool) scene;
            private readonly (bool, int, float) level;

            internal bool StockText => scene.Item3;
            internal bool HideAll => scene.Item4;
            internal bool FreeOrder => scene.Item5;
            internal bool NormalSpeed => scene.Item6;
            internal bool LegacyTween => level.Item1;
            internal int Version => level.Item2;
            internal float CamZoom => level.Item3;

            internal Inputs(scrDecorationManager manager)
            {
                var data = scnGame.instance?.levelData;
                scene = (manager, Main.Settings.InterleaveNativeImages, StockText(manager), HideAll, FreeOrder, NormalSpeed(true));
                level = data == null ? default : (data.legacyTween, data.version, data.camZoom);
            }

            public bool Equals(Inputs other) => scene.Equals(other.scene) && level.Equals(other.level);
        }

        // By VirtualFloorStore.Program, so a plan goes with its program.
        private static readonly ConditionalWeakTable<object, Plan> plans = new();

        private Inputs inputs;
        private bool kit;
        private VirtualFloorStore.SourceStamp[] stamps;
        private LevelEvent[] order;
        private Row[] rows;
        private Reject[] reasons;
        private int[] cause, members, barriers;
        private bool[] eligible, idle, layered, blending;
        private int[] ranks, ties;
        private Guest[] guests;
        // Nothing writes to these after Classify, except that Resolve adds the expressions it meets.
        private Dictionary<long, int> memberRanks;
        private Dictionary<int, HashSet<int>> slots;
        private Dictionary<string, int[]> resolved;
        private Dictionary<string, List<int>> tags;
        private Dictionary<LevelEvent, int> sources;

        private int Count => order.Length;

        internal static void Save(DecoStore store, VirtualFloorStore floors, bool[] eligible)
        {
            // Only the editor plays a chart again without loading it.
            if (floors.Program is not { } program || !preparing.HasValue || !EventData.Works) return;
            var stamps = new VirtualFloorStore.SourceStamp[store.Count];
            for (int id = 0; id < stamps.Length; id++) stamps[id] = new(store.states[id].Source);
            Keep(program, Create(store, eligible, new(store.manager), store.kit != null, stamps));
        }

        internal void Stamp(VirtualFloorStore.SourceStamp[] value) => stamps = value;

        internal static void Keep(object program, Plan plan)
        {
            plans.Remove(program);
            plans.Add(program, plan);
        }

        internal static Plan Create(DecoStore store, bool[] eligible, Inputs inputs, bool kit, VirtualFloorStore.SourceStamp[] stamps)
        {
            int count = store.Count;
            var plan = new Plan
            {
                inputs = inputs, kit = kit, stamps = stamps, order = new LevelEvent[count], rows = new Row[count], members = new int[count],
                reasons = (Reject[])store.Reasons.Clone(), cause = (int[])store.Cause.Clone(),
                eligible = (bool[])eligible.Clone(), idle = store.idle, layered = store.layered, blending = store.blending,
                ranks = store.Ranks, ties = store.Ties, guests = store.guests, memberRanks = store.memberRanks, slots = store.Slots,
                resolved = store.resolved, tags = store.tags, sources = store.sources
            };
            var index = new Dictionary<Group, int>();
            var barriers = new List<int>();
            for (int id = 0; id < count; id++)
            {
                ref var s = ref store.states[id];
                plan.order[id] = s.Source;
                plan.rows[id] = (s.External ? Row.External : 0) | (s.CanSwap ? Row.CanSwap : 0) |
                    (s.ChildPosition ? Row.Position : 0) | (s.ChildRotation ? Row.Rotation : 0) |
                    (s.ChildScale ? Row.Scale : 0);
                plan.members[id] = -1;
                if (store.groups[id] is not { } group) continue;
                if (!index.TryGetValue(group, out int n))
                {
                    index.Add(group, n = barriers.Count);
                    barriers.Add(group.Barrier);
                }
                plan.members[id] = n;
            }
            plan.barriers = barriers.ToArray();
            return plan;
        }

        internal static void Clear() => plans.Clear();

        internal static Plan Find(scnGame game, VirtualFloorStore floors)
        {
            if (floors.Program is not { } program || !plans.TryGetValue(program, out var plan)) return null;
            if (plan.inputs.Equals(new(game.decManager)) && plan.Matches(game)) return plan;
            plans.Remove(program);
            return null;
        }

        private bool Matches(scnGame game)
        {
            int next = 0;
            foreach (var e in game.decorations)
            {
                if (!Include(e)) continue;
                if (next == Count || !stamps[next++].Matches(e)) return false;
            }
            return next == Count;
        }

        // A classified store and its eligible rows, or null when the plan does not fit the scene.
        internal DecoStore Open(scnGame game, out bool[] known)
        {
            known = null;
            var store = new DecoStore(Count, allocateMaps: false) { manager = game.decManager, kit = FloorObjectKit.Create(game.decManager) };
            if (store.kit != null != kit)
            {
                store.kit?.Dispose();
                return null;
            }
            store.Reasons = (Reject[])reasons.Clone();
            store.Cause = (int[])cause.Clone();
            (store.idle, store.layered, store.blending, store.ties) = (idle, layered, blending, ties);
            (store.Ranks, store.guests, store.memberRanks, store.Slots) = (ranks, guests, memberRanks, slots);
            (store.resolved, store.tags, store.sources) = (resolved, tags, sources);
            var made = new Group[barriers.Length];
            for (int i = 0; i < made.Length; i++) made[i] = new Group { Barrier = barriers[i] };
            store.groups = new Group[Count];
            for (int id = 0; id < Count; id++)
            {
                var row = rows[id];
                store.states[id] = new DecoState
                {
                    Source = order[id], External = (row & Row.External) != 0, CanSwap = (row & Row.CanSwap) != 0,
                    ChildPosition = (row & Row.Position) != 0, ChildRotation = (row & Row.Rotation) != 0, ChildScale = (row & Row.Scale) != 0
                };
                if (members[id] >= 0) store.groups[id] = made[members[id]];
            }
            known = (bool[])eligible.Clone();
            return store;
        }
    }
}
