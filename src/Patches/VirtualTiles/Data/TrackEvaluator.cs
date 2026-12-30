using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ADOFAI;
using DG.Tweening;
using UnityEngine;
using static Potato.Scalar;
using E = ADOFAI.LevelEventType;
using Arrival = TrackAnimationType;
using Departure = TrackAnimationType2;
using Random = UnityEngine.Random;

namespace Potato;

internal sealed partial class VirtualFloorStore
{
    private struct Paint
    {
        internal Color A, B, Shadow;
        internal TrackColorType Mode;
        internal TrackColorPulse Pulse;
        internal float Duration, TextureScale, Glow, Alpha;
        internal int Length, Origin, Texture;
        internal bool Outline;
        internal TrackStyle Style;
    }

    private struct Animation
    {
        internal Arrival In;
        internal Departure Out;
        internal float Ahead, Behind, Reference, Previous;
        internal bool Enabled;
    }

    private struct Window
    {
        internal float Appear, Disappear, InDuration, OutDuration;
    }

    private struct Frame
    {
        internal double Song;
        internal float Unity, Clock, Volume;
    }

    private struct Activation
    {
        internal int Serial;
        internal double Song, Clock;
        internal float Unity, Volume;
        internal bool Scrub, Complete;
    }

    private sealed class Range
    {
        internal VirtualRangeDescriptor Descriptor;
        internal Paint Paint;
        internal Ease Ease;
        internal float Duration;
        internal int Writes, Lo, Hi;
        internal Node Owner;
        internal readonly RefList<Activation> Log = new() { Capacity = 1 };
    }

    private sealed class Node
    {
        internal int Center, MaxSerial, SubtreeMaxSerial;
        internal Range[] Low, High;
        internal Node Left, Right, Parent;
    }

    private struct Cursor
    {
        internal Range Range;
        internal int Index;
        internal ref Activation Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref Range.Log[Index];
        }
    }

    private static readonly string[] PaintKeys = { "trackColor", "secondaryTrackColor", "trackColorType",
        "trackColorAnimDuration", "trackColorPulse", "trackPulseLength", "trackStyle", "trackTexture",
        "trackTextureScale", "trackGlowIntensity" };
    private Paint basePaint = new() { A = Color.white, B = Color.white, Texture = -1, TextureScale = 1,
        Alpha = 1, Glow = 1, Duration = 2, Length = 10 };
    private Animation baseAnimation = new() { Reference = 1, Previous = 1, Enabled = true };
    private readonly List<Paint> paints = new();
    private readonly List<Animation> animations = new();
    private readonly RefList<Frame> frames = new();
    private readonly List<VirtualRangeDescriptor> descriptors = new();
    private readonly Dictionary<long, Range> ranges = new();
    private Node root;
    private readonly List<Node> treeNodes = new();
    private Cursor[] heap;
    private int heapCount, serial;
    // Direct-mapped pages bound memory independently of chart length and range width.
    private struct Checkpoint
    {
        internal int Key, Epoch, Serial, Order;
        internal double Song, NextBoundary;
        internal bool Arrived, Departed;
        internal State Channels;
    }
    private struct Memo
    {
        internal int Key, Frame, Revision, ReadKey, ReadEpoch;
        internal double Song;
        internal FloorSample Floor;
        internal TilePose Pose;
    }
    private Checkpoint uncached;
    private readonly Checkpoint[][] channelPages = new Checkpoint[256][];
    private readonly Memo[][] samples = new Memo[256][];
    private readonly List<Cursor> journal = new();
    internal int AttemptVersion { get; private set; }
    internal int FrameVersion { get; private set; }
    private ref Memo Slot(int id) => ref (samples[(id >> 5) & 255] ??= new Memo[32])[id & 31];

    internal void ReadSample(int id, double song, out FloorSample floor, out TilePose pose)
    {
        ref var slot = ref Slot(id);
        if (slot.ReadKey != id + 1 || slot.ReadEpoch != Revision - serial)
        {
            Read(id, out slot.Floor);
            slot.ReadKey = id + 1;
            slot.ReadEpoch = Revision - serial;
        }
        floor = slot.Floor;
        Eval(id, song, out pose);
    }
    private float calibration, framePitch, unityTime, volume, tweenTime;
    private double clockOrigin;
    private bool live;
    private int currentId;
    private float chartMinX, chartMaxX, chartMinY, chartMaxY;
    private double scrubTime = double.NegativeInfinity;
    // Every tween that the seek started is complete.
    private bool landed;
    internal IReadOnlyList<VirtualRangeDescriptor> Ranges => descriptors;
    internal int RangeActivationCount => serial;
    internal int Revision { get; private set; }

    internal void SetDefaults(LevelData level)
    {
        initial.Stick = level.stickToFloors;
        initial.Ease = level.planetEase;
        initial.Parts = level.planetEaseParts;
        initial.Behavior = level.planetEasePartBehavior;
        cameraLow = level.camEnabledOnLowVFX;
        basePaint = new Paint
        {
            A = level.trackColor, B = level.secondaryTrackColor, Shadow = level.trackShadowColor ?? Color.black,
            Mode = level.trackColorType, Duration = level.trackColorAnimDuration, Pulse = level.trackColorPulse,
            Length = level.trackPulseLength, Outline = level.floorIconOutlines, Style = level.trackStyle,
            Texture = Texture(level.trackSettings.GetString("trackTexture")), TextureScale = level.trackTextureScale,
            Glow = level.trackGlowIntensity / 100f, Alpha = 1
        };
        baseAnimation.In = level.trackAnimation;
        baseAnimation.Out = level.trackDisappearAnimation;
        baseAnimation.Ahead = level.trackBeatsAhead;
        baseAnimation.Behind = level.trackBeatsBehind;
        live = true;
    }

    private void ResetTracks()
    {
        paints.Clear(); animations.Clear(); frames.Clear();
        paints.Add(basePaint); animations.Add(baseAnimation);
        descriptors.Clear(); ranges.Clear(); randomIn.Clear(); randomOut.Clear(); streams.Clear();
        root = null; treeNodes.Clear(); heap = null; ClearJournal();
        scrubTime = double.NegativeInfinity;
        paused = false; framePitch = 0;
        Revision++;
    }

    // In the order of PaintKeys.
    private static readonly EventField[] PaintValues = Array.ConvertAll(PaintKeys, key => new EventField(key));
    private static readonly EventField StartTile = new("startTile"), EndTile = new("endTile"), GapLength = new("gapLength"),
        EaseField = new("ease"), PositionOffset = new("positionOffset"), RotationOffset = new("rotationOffset"),
        ScaleField = new("scale"), OpacityField = new("opacity");

    // The caller sets the texture.
    private static Paint DecodePaint(LevelEvent e, int origin) => new()
    {
        A = PaintValues[0].TryGet(e, out string a) ? a.HexToColor() : e.GetColor("trackColor"),
        B = PaintValues[1].TryGet(e, out string b) ? b.HexToColor() : e.GetColor("secondaryTrackColor"),
        Mode = PaintValues[2].Get<TrackColorType>(e), Duration = PaintValues[3].Get<float>(e),
        Pulse = PaintValues[4].Get<TrackColorPulse>(e), Length = PaintValues[5].Get<int>(e), Origin = origin,
        Style = PaintValues[6].Get<TrackStyle>(e),
        TextureScale = PaintValues[8].Get<float>(e), Glow = PaintValues[9].Get(e, 100f) / 100f
    };

    // Enabled through a field that remembers its place in the table.
    private static bool Enabled(LevelEvent e, EventField field, string key) =>
        (!field.TrySwitch(e, out bool disabled) || !disabled) && (field.TryGet(e, out object _) || e.ContainsKey(key));

    private static int PaintMask(LevelEvent e)
    {
        int mask = 0;
        for (int i = 0; i < PaintKeys.Length; i++) if (Enabled(e, PaintValues[i], PaintKeys[i])) mask |= 1 << i;
        return mask;
    }

    private static void PatchPaint(ref Paint p, in Paint value, int mask, bool recolor)
    {
        if ((mask & 1) != 0) p.A = value.A;
        if ((mask & 2) != 0) p.B = value.B;
        if ((mask & 4) != 0) { p.Mode = value.Mode; p.Origin = value.Origin; }
        if ((mask & 8) != 0) p.Duration = value.Duration;
        if ((mask & 16) != 0) p.Pulse = value.Pulse;
        if ((mask & 32) != 0) p.Length = value.Length;
        bool texture = (mask & 128) != 0 && (!recolor || value.Texture >= 0);
        if ((mask & 64) != 0 || recolor && (texture || (mask & 256) != 0)) p.Style = value.Style;
        if (texture) p.Texture = value.Texture;
        if ((mask & 256) != 0) p.TextureScale = value.TextureScale;
        if ((mask & 512) != 0) p.Glow = value.Glow;
    }

    private void TrackChange(LevelEvent e, ref Appearance carry, ref Appearance a)
    {
        bool legacy = e.eventType == E.ChangeTrack;
        if (legacy || e.eventType == E.ColorTrack)
        {
            var paint = paints[legacy ? carry.Paint : a.Paint];
            var change = DecodePaint(e, e.floor);
            change.Texture = Texture(PaintValues[7].Get<string>(e));
            PatchPaint(ref paint, in change, legacy ? 127 : PaintMask(e), false);
            if (!legacy && Enabled(e, "floorIconOutlines")) paint.Outline = e.GetBool("floorIconOutlines");
            a.Paint = paints.Count;
            paints.Add(paint);
            if (legacy || !e.GetBool("justThisTile")) carry.Paint = a.Paint;
        }
        if (legacy || e.eventType == E.AnimateTrack)
        {
            var anim = animations[a.Animation];
            if (!legacy)
            {
                anim.Enabled = Enabled(e, "trackAnimation");
                anim.Previous = anim.Reference;
                anim.Reference = speed[e.floor];
            }
            if (legacy || anim.Enabled)
            {
                anim.In = e.Get<Arrival>("trackAnimation");
                anim.Ahead = e.GetFloat("beatsAhead");
            }
            if (legacy || Enabled(e, "trackDisappearAnimation"))
            {
                anim.Out = e.Get<Departure>("trackDisappearAnimation");
                anim.Behind = e.GetFloat("beatsBehind");
            }
            a.Animation = carry.Animation = animations.Count;
            animations.Add(anim);
        }
    }

    private Window Times(int id, in Animation anim)
    {
        float c = 60f / (bpm * speed[id]);
        float factor = speed[id] / (anim.Enabled ? anim.Reference : anim.Previous);
        float ahead = anim.Ahead * factor;
        bool vertical = anim.In is Arrival.Drop or Arrival.Rise;
        float normal = Math.Min(c / songPitch * .5f, .5f);
        // Infinite speed multiplies infinity by zero. Mathf.Max(NaN, 0) is 0, so stock starts these at 0.
        float appear = (float)entryTime[id] - (vertical ? ahead * 2f : ahead) * c;
        float disappear = id + 1 < Count ? (float)entryTime[id + 1] + anim.Behind * factor * c : float.PositiveInfinity;
        float fall = c / songPitch * ahead;
        return new Window
        {
            Appear = appear > 0f ? appear : 0f, Disappear = float.IsNaN(disappear) ? 0f : disappear,
            InDuration = !vertical ? normal : float.IsNaN(fall) ? 0f : fall, OutDuration = normal
        };
    }

    // The tables lie all over the heap, so several threads read them. Textures are numbered in the order of the commands.
    private void AddRanges()
    {
        int count = 0;
        foreach (var item in commands) if (item.Type is E.MoveTrack or E.RecolorTrack) count++;
        if (count == 0) return;
        var keys = new int[count];
        var found = new Range[count];
        count = 0;
        for (int i = 0; i < commands.Count; i++)
            if (commands[i].Type is E.MoveTrack or E.RecolorTrack)
            {
                keys[count] = i;
                found[count++] = new Range();
            }
        void Part(int part)
        {
            for (int i = part * 512, end = Math.Min(count, i + 512); i < end; i++)
            {
                var item = commands[keys[i]];
                ReadRange(in item, sources[item.SourceId], found[i]);
            }
        }
        int parts = (count + 511) / 512;
        bool read = false;
        if (parts >= 4)
        {
            try
            {
                System.Threading.Tasks.Parallel.For(0, parts, Part);
                read = true;
            }
            catch (AggregateException) { } // Below the first bad event throws its own error.
        }
        if (!read) for (int i = 0; i < parts; i++) Part(i);
        for (int i = 0; i < count; i++)
        {
            var range = found[i];
            if (range.Descriptor.Type == E.RecolorTrack)
                range.Paint.Texture = Texture(PaintValues[7].Get<string>(sources[commands[keys[i]].SourceId]));
            range.Writes = Writes(range.Descriptor, range.Paint);
            descriptors.Add(range.Descriptor);
            ranges.Add(range.Descriptor.Key, range);
        }
    }

    private void ReadRange(in VirtualEvent item, LevelEvent e, Range range)
    {
        int a = Relative(StartTile.Get<Tuple<int, TileRelativeTo>>(e), item.FloorId),
            b = Relative(EndTile.Get<Tuple<int, TileRelativeTo>>(e), item.FloorId);
        int stride = checked(GapLength.Get<int>(e) + 1);
        if (stride < 1) throw new FormatException("Invalid range stride");
        var d = new VirtualRangeDescriptor { Lo = Math.Min(a, b), Hi = Math.Max(a, b), Stride = stride,
            Key = item.Key, Type = item.Type };
        range.Duration = item.Duration;
        range.Ease = EaseField.Get(e, Ease.Linear);
        if (item.Type == E.MoveTrack)
        {
            d.Mask = (Enabled(e, PositionOffset, "positionOffset") ? 1 : 0) | (Enabled(e, RotationOffset, "rotationOffset") ? 2 : 0) |
                (Enabled(e, ScaleField, "scale") ? 4 : 0) | (Enabled(e, OpacityField, "opacity") ? 8 : 0);
            d.Offset = PositionOffset.Get<Vector2>(e) * tileSize;
            d.Rotation = RotationOffset.Get<float>(e);
            d.Scale = ScaleField.Get<Vector2>(e) / 100f;
            d.Opacity = OpacityField.Get<float>(e) / 100f;
        }
        else
        {
            d.Mask = PaintMask(e);
            range.Paint = DecodePaint(e, d.Lo);
        }
        range.Descriptor = d;
        range.Lo = d.Lo;
        range.Hi = d.Hi;
    }

    private void IndexRanges()
    {
        AddRanges();
        // Keep the first camera sweep allocation-free, including sparse jumps on huge tracks.
        for (int page = 0; page < samples.Length && page * 32 < Count; page++)
        {
            samples[page] ??= new Memo[32];
            if (ranges.Count != 0) channelPages[page] ??= new Checkpoint[32];
        }
        heap = new Cursor[ranges.Count];
        int activations = ranges.Count;
        foreach (var range in ranges.Values)
        {
            var command = commands[(int)range.Descriptor.Key];
            // Repeated chart events already have distinct keys. Input and hit routes can fire again.
            if (!command.Manual && !command.RunOnHit && command.ConditionalMask == 0) continue;
            range.Log.Capacity = 8;
            activations += 7;
        }
        if (journal.Capacity < activations) journal.Capacity = activations;
        var sorted = new List<Range>(ranges.Values);
        sorted.Sort((a, b) => a.Descriptor.Lo.CompareTo(b.Descriptor.Lo));
        treeNodes.Clear();
        root = BuildNode(sorted, null, treeNodes);
        IndexPoseChanges();
        BuildStreams();
    }

    private static Node BuildNode(List<Range> items, Node parent, List<Node> nodes)
    {
        if (items.Count == 0) return null;
        int center = items[items.Count / 2].Descriptor.Lo;
        var left = new List<Range>(); var right = new List<Range>(); var middle = new List<Range>();
        foreach (var item in items)
        {
            if (item.Descriptor.Hi < center) left.Add(item);
            else if (item.Descriptor.Lo > center) right.Add(item);
            else middle.Add(item);
        }
        var low = middle.ToArray();
        middle.Sort((a, b) => b.Descriptor.Hi.CompareTo(a.Descriptor.Hi));
        var node = new Node { Center = center, Low = low, High = middle.ToArray(), Parent = parent };
        for (int i = 0; i < low.Length; i++) low[i].Owner = node;
        nodes.Add(node);
        node.Left = BuildNode(left, node, nodes);
        node.Right = BuildNode(right, node, nodes);
        return node;
    }

    private void Activate(in VirtualEvent item, double time, VirtualPhase phase)
    {
        var range = ranges[item.Key];
        double clock = Clock(time);
        bool scrub = phase == VirtualPhase.Scrub;
        bool complete = false;
        if (scrub)
        {
            float elapsed = ((float)time - (float)item.StartTime) / songPitch - calibration;
            complete = landed || time >= item.StartTime + item.Duration || Approximately((float)time, (float)(item.StartTime + item.Duration));
            // Completed tweens tie at the seek time, so their order decides which one shows.
            if (!complete) clock -= Math.Max(0, elapsed);
        }
        System.Diagnostics.Debug.Assert(journal.Count == serial);
        journal.Add(new Cursor { Range = range, Index = range.Log.Count });
        double song = scrub || phase == VirtualPhase.Timed ? item.StartTime : time;
        range.Log.Add(new Activation { Serial = checked(++serial), Song = song,
            Clock = clock, Unity = unityTime, Volume = volume, Scrub = scrub, Complete = complete });
        if (range.Owner is { } owner)
        {
            owner.MaxSerial = serial;
            for (var p = owner; p != null; p = p.Parent) p.SubtreeMaxSerial = serial;
        }
        newestSong = Math.Max(newestSong, song);
        int writes = Touches(range);
        for (int bits = writes & ~written; bits != 0; bits &= bits - 1) firsts[firstCount++] = (serial, bits & -bits);
        written |= writes;
        TrackActivation(range, song, clock, scrub, complete);
    }

    // The scratch heap is sized once at compilation. Eval runs synchronously on the session thread.
    // Backward yields the activations up to the consumed serial, newest first. Returns the writes it can yield.
    private int Query(int id, int consumed = 0)
    {
        heapCount = 0;
        int writes = 0;
        if (serial == 0) return 0;
        for (var n = root; n != null; n = id < n.Center ? n.Left : n.Right)
        {
            if (n.SubtreeMaxSerial == 0 || !backward && n.SubtreeMaxSerial <= consumed) break;
            if (n.MaxSerial == 0 || !backward && n.MaxSerial <= consumed) continue;
            bool goLeft = id < n.Center;
            var list = goLeft ? n.Low : n.High;
            for (int ri = 0; ri < list.Length; ri++)
            {
                var r = list[ri];
                ref readonly var d = ref r.Descriptor;
                if (goLeft ? id < d.Lo : id > d.Hi) break;
                int logCount = r.Log.Count;
                if (logCount == 0 || d.Stride != 1 && (id - d.Lo) % d.Stride != 0 && d.Type != E.RecolorTrack) continue;
                var logRaw = r.Log.Raw;
                int index = 0;
                if (consumed != 0 || backward)
                {
                    if (!backward && logRaw[logCount - 1].Serial <= consumed) continue;
                    int end = logCount;
                    while (index < end)
                    {
                        int mid = (index + end) >> 1;
                        if (logRaw[mid].Serial <= consumed) index = mid + 1;
                        else end = mid;
                    }
                    if (backward && --index < 0) continue;
                }
                writes |= Touches(r);
                int ser = logRaw[index].Serial;
                int k = heapCount++;
                while (k > 0)
                {
                    int parent = (k - 1) >> 1;
                    if (!After(heap[parent].Current.Serial, ser)) break;
                    heap[k] = heap[parent];
                    k = parent;
                }
                heap[k] = new Cursor { Range = r, Index = index };
            }
        }
        return writes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool After(int a, int b) => backward ? a < b : a > b;

    private Cursor Pop()
    {
        Cursor result = heap[0], tail = result;
        tail.Index += backward ? -1 : 1;
        if ((uint)tail.Index >= (uint)tail.Range.Log.Count) tail = heap[--heapCount];
        if (heapCount == 0) return result;
        int tailSer = tail.Current.Serial;
        int k = 0;
        while (true)
        {
            int child = (k << 1) + 1;
            if (child >= heapCount) break;
            int childSer = heap[child].Current.Serial;
            if (child + 1 < heapCount)
            {
                int rightSer = heap[child + 1].Current.Serial;
                if (After(childSer, rightSer)) { child++; childSer = rightSer; }
            }
            if (!After(tailSer, childSer)) break;
            heap[k] = heap[child];
            k = child;
        }
        heap[k] = tail;
        return result;
    }

    // The work that one range can do, one bit for each property. A NaN target leaves its axis alone.
    private const int MovesX = 1, MovesY = 2, ScalesX = 4, ScalesY = 8, Rotates = 16, Fades = 32, Glows = 64, PaintShift = 7,
        PaintFields = 1023 << PaintShift, PaintMode = 4 << PaintShift, PaintDuration = 8 << PaintShift, Recolors = 1 << 17,
        Budget = 16, Trail = 256;
    // The first activation that wrote each property, oldest first.
    private readonly (int Serial, int Bit)[] firsts = new (int, int)[18];
    private int firstCount, written;
    private double newestSong = double.NegativeInfinity;
    private readonly Cursor[] trail = new Cursor[Trail];
    private bool backward;

    private static int Writes(in VirtualRangeDescriptor d, in Paint paint)
    {
        int enabled = d.Mask;
        int Bit(int mask, float target, int bit) => (enabled & mask) != 0 && !float.IsNaN(target) ? bit : 0;
        if (d.Type == E.MoveTrack)
            return Bit(1, d.Offset.x, MovesX) | Bit(1, d.Offset.y, MovesY) | Bit(2, d.Rotation, Rotates) |
                Bit(4, d.Scale.x, ScalesX) | Bit(4, d.Scale.y, ScalesY) | Bit(8, d.Opacity, Fades);
        int fields = d.Mask & 1023;
        if (paint.Texture < 0) fields &= ~128;
        if ((fields & (128 | 256)) != 0) fields |= 64;
        return Recolors | fields << PaintShift | Bit(512, paint.Glow, Glows);
    }

    // Every recolour divides the pulse duration by the pitch, so it changes that field too.
    private int Touches(Range range) => range.Writes | ((range.Writes & Recolors) != 0 && songPitch != 1 ? PaintDuration : 0);

    // The writes of one channel, newest first. Channel.Write skips a target close to the current value and keeps
    // that value, so a write surely stored its own target only when the write before it aimed elsewhere.
    private struct Probe
    {
        internal int Start, Count;
        private float last;

        // True when a replay from this write ends in the exact state, whatever came before it.
        internal bool See(float target, int at, bool rotation = false)
        {
            float turned = rotation ? (target % 360 + 360) % 360 : target;
            Start = at;
            // The newest write also needs an exact starting value.
            if (++Count > 2 && Apart(target, last) && Apart(turned, last)) return true;
            last = target;
            return false;
        }

        private static bool Apart(float a, float b) =>
            Abs((float)(a - b)) > 1e-5f * Math.Max(Abs(a), Abs(b)) + 1e-36f;
    }

    // Replays only the ranges that can still show on a floor. A property needs nothing older than its last sure
    // write. False when the floor needs the whole history.
    private bool Recent(int id, double song, in Appearance a, Vector3 origin, ref State s, ref int order)
    {
        if (song < newestSong || (written & Recolors) != 0 && paints[a.Paint].Mode == TrackColorType.Rainbow) return false;
        Probe x = default, y = default, sx = default, sy = default, rotation = default, alpha = default, glow = default;
        int pending = written, first = firstCount, count = 0, recolors = 0, paint = 0, index = serial;
        bool heaped = false;
        for (int steps = 0; pending != 0; steps++)
        {
            if (!heaped && steps == Budget)
            {
                // The rest of the journal is mostly about other floors. Ask the interval tree instead.
                backward = heaped = true;
                int older = Query(id, index);
                if ((pending & ScalesY & ~older) != 0) pending = Rescale(pending, index + 1, ref sx);
                pending &= older;
                if (pending == 0) break;
            }
            if (heaped ? heapCount == 0 : index == 0) break;
            var cursor = heaped ? Pop() : journal[--index];
            var range = cursor.Range;
            int now = heaped ? range.Log[cursor.Index].Serial : index + 1;
            if (id >= range.Lo && id <= range.Hi)
            {
                ref var d = ref range.Descriptor;
                bool scrub = range.Log[cursor.Index].Scrub;
                if ((id - d.Lo) % d.Stride != 0 && !(scrub && d.Type == E.RecolorTrack)) goto Older;
                // A scrub moves the clocks of every channel.
                if (scrub || count == Trail) { backward = false; return false; }
                int writes = range.Writes, at = count + 1;
                trail[count++] = cursor;
                if ((writes & Recolors) != 0)
                {
                    if ((writes & PaintMode) != 0 && range.Paint.Mode == TrackColorType.Rainbow) { backward = false; return false; }
                    if ((pending & (PaintFields | Recolors)) != 0) paint = at;
                    if ((writes & pending & Glows) != 0 && glow.See(range.Paint.Glow, at)) pending &= ~Glows;
                    // The newest recolour blends from the paint before it, so that paint must be exact.
                    pending &= ~(Recolors | (++recolors > 1 ? writes & PaintFields : 0));
                }
                else
                {
                    if ((writes & pending & MovesX) != 0 && x.See(origin.x + d.Offset.x, at)) pending &= ~MovesX;
                    if ((writes & pending & MovesY) != 0 && y.See(origin.y + d.Offset.y, at)) pending &= ~MovesY;
                    if ((writes & pending & Rotates) != 0 && rotation.See(d.Rotation, at, true)) pending &= ~Rotates;
                    if ((writes & pending & Fades) != 0 && alpha.See(d.Opacity, at)) pending &= ~Fades;
                    if ((writes & pending & ScalesY) != 0 && sy.See(d.Scale.y, at)) pending = Rescale(pending & ~ScalesY, now, ref sx);
                    if ((writes & ScalesX) != 0)
                    {
                        if ((pending & ScalesX) != 0) { if (sx.See(d.Scale.x, at)) pending &= ~ScalesX; }
                        else if ((pending & ScalesY) != 0) sx.Start = at;
                    }
                }
            }
        Older:
            for (; first > 0 && firsts[first - 1].Serial >= now; first--)
            {
                int bit = firsts[first - 1].Bit;
                if (bit == ScalesY && (pending & ScalesY) != 0) pending = Rescale(pending, now, ref sx);
                pending &= ~bit;
            }
        }
        backward = false;
        int position = Math.Max(x.Start, y.Start), scale = Math.Max(sx.Start, sy.Start);
        for (int i = count; i > 0; i--)
        {
            int mask = i <= position ? 1 : 0;
            if (i <= rotation.Start) mask |= 2;
            if (i <= scale) mask |= 4;
            if (i <= alpha.Start) mask |= 8;
            ref var cursor = ref trail[i - 1];
            bool recolor = cursor.Range.Descriptor.Type == E.RecolorTrack;
            if (recolor && i > paint)
            {
                // Only its glow can still show.
                if (i <= glow.Start) Shine(ref s, cursor, ++order);
                continue;
            }
            if (!recolor && (cursor.Range.Descriptor.Mask & mask) == 0) continue;
            ApplyRange(ref s, cursor, id, -1, origin, ++order, recolor ? -1 : mask);
        }
        return true;
    }

    // What a recolour does to the glow in ApplyRange.
    private static void Shine(ref State s, in Cursor cursor, int order)
    {
        var r = cursor.Range;
        ref readonly var activation = ref cursor.Current;
        s.Glow.Duration = 0;
        if ((r.Descriptor.Mask & 512) != 0) s.Glow.Write(r.Paint.Glow, activation.Clock, activation.Complete ? 0 : r.Duration, r.Ease, order);
    }

    // Vertical scale writes even a near target when the horizontal scale moves. The horizontal state must
    // therefore be exact from before the oldest vertical write that counts.
    private int Rescale(int pending, int serial, ref Probe horizontal)
    {
        horizontal.Count = 0;
        for (int i = 0; i < firstCount; i++)
            if (firsts[i].Bit == ScalesX && firsts[i].Serial < serial) return pending | ScalesX;
        return pending & ~ScalesX;
    }

    // Before the song starts, dspTimeSong is stale or zero. Hold the seek state, as scrVfxPlus.Update does.
    // Later the audio clock corrects itself a few milliseconds back many times a second. Stock never takes back what has started.
    internal double VisualTime(double song, bool started) => double.IsNegativeInfinity(scrubTime) ? song : !started ? scrubTime :
        Math.Max(Math.Max(song, scrubTime), frames.Count == 0 ? scrubTime : frames[frames.Count - 1].Song);

    internal void SetFrame(double songTime, float unityTime, double tweenTime, float pitch,
        float calibration, float volume, int currentId, bool paused)
    {
        FrameVersion++;
        if (frames.Count == 0 && !paused || songTime < frameSong || calibration != this.calibration || pitch != framePitch) Revision++;
        frameSong = songTime;
        this.unityTime = unityTime;
        if (frames.Count == 0 && !anchored) clockOrigin = tweenTime - (float)((double.IsNegativeInfinity(scrubTime) ? songTime : scrubTime) / songPitch);
        this.tweenTime = (float)(tweenTime - clockOrigin);
        PruneRunning();
        framePitch = pitch;
        this.calibration = calibration;
        this.volume = volume;
        this.currentId = currentId;
        this.paused = paused;
        if (!paused)
        {
            var f = new Frame { Song = songTime, Unity = unityTime, Clock = this.tweenTime, Volume = volume };
            // The first frame anchors tweens created by Seek, and later frames anchor animations that started there.
            // Holding at the same song time (e.g. during a dspTime snap-back) must not shift those start clocks.
            if (frames.Count != 0 && songTime <= scrubTime) return;
            // Frames can share a song time. Each keeps its volume, and the first one dates the tweens that start there.
            if (frames.Count == 0 || frames[frames.Count - 1].Song <= songTime) frames.Add(f);
        }
    }

    // The tweens of a seek run from that moment, so the frame after it already counts.
    private bool anchored;
    internal void Anchor(double tweenTime)
    {
        clockOrigin = tweenTime - (float)(scrubTime / songPitch);
        anchored = true;
    }

    // The clock of this frame: seconds that follow the frame time, not the song.
    internal double TweenClock => Clock(frameSong);

    private double Clock(double song) => frames.Count != 0 && song == frameSong ? tweenTime : FirstClock(song);

    // The clock of the first frame that reached this song time.
    private double FirstClock(double song)
    {
        if (frames.Count == 0) return song / songPitch;
        int lo = 0, hi = frames.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (frames[mid].Song < song) lo = mid + 1; else hi = mid;
        }
        if (lo == 0 && song <= scrubTime)
            return frames[0].Clock - (scrubTime - song) / songPitch + calibration;
        return lo < frames.Count ? frames[lo].Clock : tweenTime + (song - frameSong) / (framePitch > 0 ? framePitch : songPitch);
    }

    // A seek runs earlier work at its own fixed clock. Clock(scrubTime) stays live while the song is held there.
    private double Past(double at) => at <= scrubTime ? scrubTime / songPitch : FirstClock(at);

    private double AnimationStart(float threshold, ref float duration)
    {
        if (threshold > scrubTime) return FirstClock(threshold);
        if (landed || scrubTime >= (double)threshold + duration || Approximately((float)scrubTime, threshold + duration)) duration = 0;
        return scrubTime / songPitch - (duration == 0 ? 0 : Math.Max(0, ((float)scrubTime - threshold) / songPitch - calibration));
    }

    private float VolumeAt(float time)
    {
        int lo = 0, hi = frames.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (frames[mid].Unity <= time) lo = mid + 1; else hi = mid;
        }
        return lo == 0 ? 0 : frames[lo - 1].Volume;
    }

    private struct Stream
    {
        internal int Id, End;
        internal bool Out;
        internal Animation Animation;
        internal float Start;
    }
    private readonly List<Stream> streams = new();
    // Unfinished streams, ordered by their next start.
    private int[] queue = Array.Empty<int>(), ready = Array.Empty<int>();
    private int queued;
    private readonly Dictionary<int, Vector3> randomIn = new(), randomOut = new();
    private bool capped, scatter, assemble, floorOrder;
    private float frontier;
    private int frontierId;

    // Within a constant-speed animation run the float starts are monotone, including ties.
    private void BuildStreams()
    {
        streams.Clear();
        scatter = assemble = false;
        longest = 0;
        int start = 0;
        for (int run = 0; run < runs.Count;)
        {
            int index = runs[run++].Animation;
            while (run < runs.Count && runs[run].Animation == index) run++;
            int limit = run < runs.Count ? runs[run].First : Count;
            var anim = animations[index];
            if (anim.In == Arrival.None && anim.Out == Departure.None) { start = limit; continue; }
            if (anim.In is Arrival.Assemble or Arrival.Assemble_Far) assemble = true;
            if (anim.Out is Departure.Scatter or Departure.Scatter_Far) scatter = true;
            while (start < limit)
            {
                float rate = speed[start];
                int end = start + 1;
                while (end < limit && speed[end] == rate) end++;
                if (anim.In != Arrival.None) AddStream(start, end, anim, false);
                if (anim.Out != Departure.None) AddStream(start, Math.Min(end, Count - 1), anim, true);
                start = end;
            }
        }
        // shortcut: reserve 360 Hz plus countdown, capped for marathon tracks; retain exact history above it.
        int history = (int)Math.Min(262144, 360 * (10 + entryTime[Count - 1] / songPitch));
        if (history > frames.Capacity) frames.Capacity = history;
        if (assemble) randomIn.EnsureCapacity(Math.Min(Count, 65536));
        if (scatter) randomOut.EnsureCapacity(Math.Min(Count, 65536));
        capped = false;
        QueueStreams();
    }

    private void QueueStreams()
    {
        if (queue.Length < streams.Count)
        {
            queue = new int[streams.Count];
            ready = new int[streams.Count];
        }
        queued = 0;
        for (int i = 0; i < streams.Count; i++) Enqueue(i);
    }

    private void Enqueue(int index)
    {
        var s = streams[index];
        // Also rejects NaN, which would never leave the queue.
        if (!(s.Start < float.PositiveInfinity)) return;
        int k = queued++;
        while (k > 0 && Earlier(in s, streams[queue[(k - 1) / 2]]))
        {
            queue[k] = queue[(k - 1) / 2];
            k = (k - 1) / 2;
        }
        queue[k] = index;
    }

    private int Dequeue()
    {
        int result = queue[0], tail = queue[--queued], k = 0;
        var s = streams[tail];
        while (k * 2 + 1 < queued)
        {
            int child = k * 2 + 1;
            if (child + 1 < queued && Earlier(streams[queue[child + 1]], streams[queue[child]])) child++;
            if (!Earlier(streams[queue[child]], in s)) break;
            queue[k] = queue[child];
            k = child;
        }
        queue[k] = tail;
        return result;
    }

    private void AddStream(int first, int end, Animation anim, bool departure)
    {
        if (first >= end) return;
        var times = Times(first, in anim);
        longest = Math.Max(longest, departure ? times.OutDuration : times.InDuration);
        streams.Add(new Stream { Id = first, End = end, Animation = anim, Out = departure,
            Start = departure ? times.Disappear : times.Appear });
    }

    private void ClearJournal()
    {
        serial = firstCount = written = 0;
        newestSong = double.NegativeInfinity;
        journal.Clear();
        for (int i = 0; i < treeNodes.Count; i++) treeNodes[i].MaxSerial = treeNodes[i].SubtreeMaxSerial = 0;
        ClearRunning();
    }

    private void ResetAttempt(float time)
    {
        AttemptVersion++;
        foreach (var range in ranges.Values) range.Log.Clear();
        ClearJournal();
        Revision++;
        scrubTime = time;
        anchored = false;
        frames.Clear();
        randomIn.Clear(); randomOut.Clear();
        BuildStreams();
        for (int i = 0; i < streams.Count; i++)
        {
            var s = streams[i];
            if (live && !s.Out && s.Animation.In is Arrival.Assemble or Arrival.Assemble_Far)
                for (int id = s.Id; id < s.End; id++) Randomize(id, false, s.Animation);
            int to = StreamEnd(in s, time, Count, true);
            if (s.Out && live && (scatter || assemble))
                for (int id = s.Id; id < to; id++) Randomize(id, true, s.Animation);
            MoveStream(i, s, to);
        }
        QueueStreams();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void Randomize(int id, bool departure, Animation anim)
    {
        if (!live) return;
        if (departure)
        {
            float angle = Random.Range(-75f, 75f);
            if (anim.Out is not (Departure.Scatter or Departure.Scatter_Far)) return;
            float radius = anim.Out == Departure.Scatter ? 4 : 8;
            randomOut[id] = new Vector3(Random.Range(-radius, radius), Random.Range(-radius, radius), angle);
        }
        else
        {
            float radius = anim.In == Arrival.Assemble ? 4 : 8;
            randomIn[id] = new Vector3(Random.Range(-radius, radius), Random.Range(-radius, radius), Random.Range(-75f, 75f));
        }
    }

    private int StreamEnd(in Stream s, double time, int floor, bool inclusive)
    {
        // A frame normally starts a few tiles of a long stream, so gallop before bisecting.
        int lo = s.Id, hi = s.End, step = 1;
        while (lo < hi)
        {
            int mid = step < hi - lo ? lo + step - 1 : (lo + hi) / 2;
            var t = Times(mid, in s.Animation);
            float key = s.Out ? t.Disappear : t.Appear;
            if (key < time || key == time && (mid < floor || inclusive && mid == floor))
            {
                lo = mid + 1;
                if (step < hi - lo) step *= 2;
            }
            else { hi = mid; step = int.MaxValue; }
        }
        return lo;
    }

    private void MoveStream(int index, Stream s, int to)
    {
        s.Id = to;
        if (s.Id == s.End) s.Start = float.PositiveInfinity;
        else
        {
            var t = Times(to, in s.Animation);
            s.Start = s.Out ? t.Disappear : t.Appear;
        }
        streams[index] = s;
    }

    private static bool Earlier(in Stream a, in Stream b) => a.Start < b.Start ||
        a.Start == b.Start && (a.Id < b.Id || a.Id == b.Id && !a.Out && b.Out);

    private void AdvanceAnimations(double time, int floor, bool inclusive, ref int budget)
    {
        if (capped) { capped = false; Revision++; }
        if (queued == 0 || !(streams[queue[0]].Start <= time)) return;
        // Fade-only charts can expose millions of starts per second. Count whole monotone spans,
        // then cut at the exact (float start, floor) frontier only on a capped update.
        if (!live || !scatter)
        {
            int count = 0;
            long most = 0;
            while (queued != 0 && streams[queue[0]].Start <= time)
            {
                var s = streams[ready[count++] = Dequeue()];
                most += s.End - s.Id;
            }
            // Assemble consumes Random in stream order.
            if (count > 1 && live && assemble) Array.Sort(ready, 0, count);
            if (most > budget && OverBudget(count, time, floor, inclusive, budget))
            {
                long lo = -2139095040, hi = 2139095040;
                while (lo < hi)
                {
                    long mid = lo + ((hi - lo) >> 1);
                    if (OverBudget(count, FloatKey((int)mid), Count, true, budget)) hi = mid;
                    else lo = mid + 1;
                }
                time = frontier = FloatKey((int)lo);
                int left = 0, right = Count;
                while (left < right)
                {
                    int mid = left + ((right - left) >> 1);
                    if (OverBudget(count, time, mid, true, budget)) right = mid;
                    else left = mid + 1;
                }
                floor = frontierId = left;
                inclusive = false;
                capped = true;
            }
            for (int i = 0; i < count; i++)
            {
                var s = streams[ready[i]];
                if (s.Start > time) continue;
                int to = StreamEnd(s, time, floor, inclusive);
                budget -= to - s.Id;
                if (s.Out && live && assemble)
                    for (int id = s.Id; id < to; id++) Randomize(id, true, s.Animation);
                MoveStream(ready[i], s, to);
            }
            // Both starts can share one floor/time. Arrival is first.
            for (int i = 0; capped && budget != 0 && i < count; i++)
            {
                var s = streams[ready[i]];
                if (s.Out || s.Id != floor || s.Start != time) continue;
                MoveStream(ready[i], s, s.Id + 1);
                budget--;
                break;
            }
            for (int i = 0; i < count; i++) Enqueue(ready[i]);
            return;
        }
        while (Due(time, floor, inclusive))
        {
            var s = streams[queue[0]];
            if (budget == 0) { capped = true; frontier = s.Start; frontierId = s.Id; return; }
            int best = Dequeue();
            int to;
            if (!Due(time, floor, inclusive)) to = StreamEnd(s, time, floor, inclusive);
            else
            {
                var second = streams[queue[0]];
                to = StreamEnd(s, second.Start, second.Id, !s.Out && second.Out);
            }
            to = Math.Min(to, s.Id + budget);
            if (s.Out && live)
                for (int id = s.Id; id < to; id++) Randomize(id, true, s.Animation);
            budget -= to - s.Id;
            MoveStream(best, s, to);
            Enqueue(best);
        }
    }

    private bool Due(double time, int floor, bool inclusive)
    {
        if (queued == 0) return false;
        var s = streams[queue[0]];
        return s.Start < time || s.Start == time && (s.Id < floor || inclusive && s.Id == floor);
    }

    private static unsafe float FloatKey(int key)
    {
        if (key < 0) key ^= int.MaxValue;
        return *(float*)&key;
    }

    private bool OverBudget(int count, double time, int floor, bool inclusive, int budget)
    {
        for (int i = 0; i < count; i++)
        {
            var s = streams[ready[i]];
            if (s.Start > time) continue;
            budget -= StreamEnd(s, time, floor, inclusive) - s.Id;
            if (budget < 0) return true;
        }
        return false;
    }

    private static bool Approximately(float a, float b) =>
        Abs((float)(a - b)) < Math.Max(1e-6f * Math.Max(Abs(a), Abs(b)), 8 * float.Epsilon);

    private struct Channel
    {
        internal float From, To, Duration;
        internal double Start;
        internal Ease Ease;
        internal int Order;
        internal Channel(float value) : this() { From = To = value; }
        // The same for a channel that is all zero.
        internal void Rest(float value) { From = value; To = value; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float At(double clock)
        {
            if (Duration <= 0 || clock >= Start + Duration) return To;
            if (clock <= Start) return From;
            return EvaluateAt(clock);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private float EvaluateAt(double clock) =>
            From + (To - From) * VirtualTween.Eval(Ease, (float)(clock - Start), Duration);
        internal void Write(float target, double start, float duration, Ease ease, int order, bool rotation = false, bool force = false)
        {
            if (float.IsNaN(target)) return;
            float previous = To;
            Duration = 0;
            if (!force && Approximately(rotation ? (previous % 360 + 360) % 360 : previous, target)) return;
            From = previous; To = target; Start = start; Duration = duration; Ease = ease; Order = order;
        }

        internal void Scrub(in Activation a)
        {
            if (a.Complete) Duration = 0;
            Start = a.Clock;
        }
    }

    private struct State
    {
        internal Channel X, Y, SX, SY, VectorX, VectorY, VectorSX, VectorSY, Rotation, Alpha, Glow, ColorMix;
        internal Paint Paint;
        internal Paint OldPaint;
        internal float Extend, OldUnity, OldVolume;
        internal int Order;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Combined(in Channel axis, in Channel vector, double clock)
    {
        if (axis.Order == 0) return vector.At(clock);
        if (vector.Order == 0) return axis.At(clock);
        double a = Math.Min(clock, axis.Start + axis.Duration), b = Math.Min(clock, vector.Start + vector.Duration);
        return a > b || a == b && axis.Order > vector.Order ? axis.At(clock) : vector.At(clock);
    }

    private static void Axis(ref Channel axis, in Channel vector, float target, double start, double at,
        float duration, Ease ease, int order, bool force = false)
    {
        if (float.IsNaN(target)) return;
        // A running same-key tween completes first. Otherwise DOTween samples the transform,
        // which may have been written by a whole-vector appearance or departure.
        if (axis.Order == 0 || axis.Start + axis.Duration <= at)
            axis.To = Combined(axis, vector, at);
        axis.Write(target, start, duration, ease, order, force: force);
    }

    private static void VectorWrite(ref Channel vector, in Channel axis, float target, double start, double at,
        float duration, Ease ease, int order)
    {
        if (vector.Order == 0 || vector.Start + vector.Duration <= at)
            vector.To = Combined(axis, vector, at);
        vector.Write(target, start, duration, ease, order, force: true);
    }

    private static Color Stripe(in Paint p, int id, int parity) => p.Mode == TrackColorType.Stripes &&
        (parity < 0 ? (p.Origin - id) % 2 != 0 : parity != 0) ? p.B : p.A;

    private Color Pixel(in Paint paint, int id, int parity, float time, float volume)
    {
        if (paint.Mode is TrackColorType.Single or TrackColorType.Stripes || paint.Duration <= 0)
            return Stripe(paint, id, parity);
        float d = paint.Duration;
        float fraction = paint.Length > 0 ? 1f / paint.Length * ((float)id % paint.Length) : 0;
        float offset = paint.Pulse == TrackColorPulse.Forward ? (1f - fraction) * d :
            paint.Pulse == TrackColorPulse.Backward ? fraction * d : 0;
        float t = time + offset;
        switch (paint.Mode)
        {
            case TrackColorType.Rainbow:
                Color.RGBToHSV(paint.A, out _, out float sat, out float value);
                Color rainbow = Color.HSVToRGB(t / d % 1f, sat, value);
                rainbow.a = paint.Alpha;
                return rainbow;
            case TrackColorType.Switch: return t % d < d / 2f ? paint.A : paint.B;
            case TrackColorType.Glow: return Color.LerpUnclamped(paint.A, paint.B, (1f - (float)Math.Cos((float)T * (t / d))) / 2f);
            case TrackColorType.Blink: return Color.Lerp(paint.A, paint.B, t % d / d);
            case TrackColorType.Volume:
                return Color.Lerp(paint.A, paint.B, paint.Pulse == TrackColorPulse.None ? volume : VolumeAt(time - (d - offset)));
            default: return paint.A;
        }
    }

    private void ApplyRange(ref State s, in Cursor cursor, int id, int parity, Vector3 origin, int order, int mask = -1)
    {
        var r = cursor.Range;
        ref readonly var d = ref r.Descriptor;
        mask &= d.Mask;
        ref readonly var activation = ref cursor.Current;
        double start = activation.Clock, at = activation.Scrub ? scrubTime / songPitch : start;
        if ((id - d.Lo) % d.Stride != 0)
        {
            if (activation.Scrub) { s.Glow.Scrub(activation); s.ColorMix.Scrub(activation); }
            return;
        }
        float duration = activation.Complete ? 0 : r.Duration;
        if (d.Type == E.MoveTrack)
        {
            if ((mask & 1) != 0)
            {
                Axis(ref s.X, s.VectorX, origin.x + d.Offset.x, start, at, duration, r.Ease, order);
                Axis(ref s.Y, s.VectorY, origin.y + d.Offset.y, start, at, duration, r.Ease, order);
            }
            if ((mask & 2) != 0) s.Rotation.Write(d.Rotation, start, duration, r.Ease, order, true);
            if ((mask & 4) != 0)
            {
                float capturedX = Combined(s.SX, s.VectorSX, at);
                Axis(ref s.SX, s.VectorSX, d.Scale.x, start, at, duration, r.Ease, order);
                Axis(ref s.SY, s.VectorSY, d.Scale.y, start, at, duration, r.Ease, order,
                    !Approximately(capturedX, Combined(s.SX, s.VectorSX, at)));
            }
            if ((mask & 8) != 0) s.Alpha.Write(d.Opacity, start, duration, r.Ease, order);
            if (activation.Scrub && parity < 0)
            {
                s.X.Scrub(activation); s.Y.Scrub(activation); s.Rotation.Scrub(activation);
                s.SX.Scrub(activation); s.SY.Scrub(activation); s.Alpha.Scrub(activation);
                s.VectorX.Scrub(activation); s.VectorY.Scrub(activation);
                s.VectorSX.Scrub(activation); s.VectorSY.Scrub(activation);
                s.Glow.Scrub(activation); s.ColorMix.Scrub(activation);
            }
        }
        else
        {
            s.OldPaint = s.Paint;
            s.OldUnity = activation.Unity;
            s.OldVolume = activation.Volume;
            s.Glow.Duration = 0;
            PatchPaint(ref s.Paint, in r.Paint, mask, true);
            // Rainbow keeps the renderer's existing alpha.
            if (s.Paint.Mode == TrackColorType.Rainbow)
                s.Paint.Alpha = Pixel(in s.OldPaint, id, parity, s.OldUnity, s.OldVolume).a;
            s.Paint.Duration /= songPitch;
            s.ColorMix = new Channel(1);
            if (s.Paint.Mode is TrackColorType.Single or TrackColorType.Stripes && s.Paint.Origin != -1 && parity < 0)
            {
                s.ColorMix = new Channel(0);
                s.ColorMix.Write(1, start, duration, r.Ease, order);
            }
            if ((mask & 512) != 0 && parity < 0) s.Glow.Write(s.Paint.Glow, start, duration, r.Ease, order);
        }
    }

    private static void Reset(ref Channel channel, float value, double clock)
    {
        if (channel.Order == 0 || channel.Start + channel.Duration <= clock + 1e-6) channel = new Channel(value);
    }

    private static void Reset(ref Channel axis, ref Channel vector, float value, double clock)
    {
        Reset(ref axis, value, clock);
        Reset(ref vector, value, clock);
    }

    private static void Setup(ref State s, Arrival mode, Vector3 origin, Vector3 random, double clock)
    {
        if (mode == Arrival.Fade) Reset(ref s.Alpha, 0, clock);
        if (mode == Arrival.Extend) s.Extend = 0;
        if (mode is Arrival.Grow or Arrival.Grow_Spin or Arrival.Drop or Arrival.Rise or Arrival.Extend)
        {
            Reset(ref s.SX, ref s.VectorSX, 0, clock);
            Reset(ref s.SY, ref s.VectorSY, 0, clock);
        }
        if (mode == Arrival.Grow_Spin) Reset(ref s.Rotation, -180, clock);
        if (mode is Arrival.Drop or Arrival.Rise)
        {
            Reset(ref s.X, ref s.VectorX, origin.x, clock);
            Reset(ref s.Y, ref s.VectorY, origin.y + (mode == Arrival.Drop ? 8 : -8), clock);
        }
        if (mode is Arrival.Assemble or Arrival.Assemble_Far)
        {
            Reset(ref s.X, ref s.VectorX, origin.x + random.x, clock);
            Reset(ref s.Y, ref s.VectorY, origin.y + random.y, clock);
            Reset(ref s.Rotation, random.z, clock);
        }
    }

    private void Animate(ref State s, int id, Vector3 origin, Vector3 neighbor, in Animation anim, in Window times,
        bool departure, int order, double clock)
    {
        float duration = departure ? times.OutDuration : times.InDuration;
        float threshold = departure ? times.Disappear : times.Appear;
        double start = AnimationStart(threshold, ref duration), at = Math.Max(start, Past(threshold));
        if (!departure)
        {
            bool vertical = anim.In is Arrival.Drop or Arrival.Rise;
            if (anim.In == Arrival.Extend)
            {
                s.VectorX = new Channel(neighbor.x); s.VectorY = new Channel(neighbor.y);
                Reset(ref s.Rotation, 0, at);
                s.Extend = duration <= 0 ? 1 : (float)Math.Sin(Math.Min(1, Math.Max(0, (clock - start) / duration)) * Math.PI / 2);
            }
            if (anim.In is Arrival.Assemble or Arrival.Assemble_Far or Arrival.Grow_Spin)
                s.Rotation.Write(0, start, duration, Ease.OutSine, order);
            if (anim.In == Arrival.Fade) s.Alpha.Write(1, start, duration, Ease.Linear, order);
            if (vertical || anim.In is Arrival.Grow or Arrival.Grow_Spin or Arrival.Extend)
            {
                float d = vertical ? duration / 8f : duration;
                var ease = anim.In == Arrival.Extend ? Ease.OutSine : Ease.OutQuad;
                if (anim.In == Arrival.Extend) { Reset(ref s.SX, ref s.VectorSX, 0, at); Reset(ref s.SY, ref s.VectorSY, 0, at); }
                VectorWrite(ref s.VectorSX, s.SX, 1, start, at, d, ease, order);
                VectorWrite(ref s.VectorSY, s.SY, 1, start, at, d, ease, order);
            }
            if (anim.In == Arrival.Extend)
            {
                s.VectorX.Write(origin.x, start, duration, Ease.OutSine, order, force: true);
                s.VectorY.Write(origin.y, start, duration, Ease.OutSine, order, force: true);
            }
            else
            {
                VectorWrite(ref s.VectorX, s.X, origin.x, start, at, duration, vertical ? Ease.Linear : Ease.OutSine, order);
                VectorWrite(ref s.VectorY, s.Y, origin.y, start, at, duration, vertical ? Ease.Linear : Ease.OutSine, order);
            }
            return;
        }
        switch (anim.Out)
        {
            case Departure.Fade: s.Alpha.Write(0, start, duration, Ease.Linear, order); break;
            case Departure.Retract:
                s.Order -= 15;
                VectorWrite(ref s.VectorX, s.X, neighbor.x, start, at, duration, Ease.OutSine, order);
                VectorWrite(ref s.VectorY, s.Y, neighbor.y, start, at, duration, Ease.OutSine, order);
                VectorWrite(ref s.VectorSX, s.SX, 0, start, at, duration, Ease.OutSine, order);
                VectorWrite(ref s.VectorSY, s.SY, 0, start, at, duration, Ease.OutSine, order);
                break;
            case Departure.Shrink: case Departure.Shrink_Spin:
                VectorWrite(ref s.VectorSX, s.SX, 0, start, at, duration, Ease.OutQuad, order);
                VectorWrite(ref s.VectorSY, s.SY, 0, start, at, duration, Ease.OutQuad, order);
                if (anim.Out == Departure.Shrink_Spin) s.Rotation.Write(-180, start, duration, Ease.OutSine, order);
                break;
            case Departure.Scatter: case Departure.Scatter_Far:
                s.Order = 97;
                randomOut.TryGetValue(id, out var scatter);
                VectorWrite(ref s.VectorX, s.X, Combined(s.X, s.VectorX, at) + scatter.x, start, at, duration, Ease.OutSine, order);
                VectorWrite(ref s.VectorY, s.Y, Combined(s.Y, s.VectorY, at) + scatter.y, start, at, duration, Ease.OutSine, order);
                s.Rotation.Write(scatter.z, start, duration, Ease.OutSine, order);
                break;
        }
    }

    // Stock advances running tweens before a planet lands, and starts new ones after it. False once SetFrame ran in this frame.
    internal bool EvalLanding(int id, float unityTime, double tweenTime, out TilePose pose)
    {
        pose = default;
        if (frames.Count == 0 || unityTime == this.unityTime) return false;
        float clock = this.tweenTime;
        this.tweenTime = (float)(tweenTime - clockOrigin);
        FrameVersion++;
        try { Eval(id, frameSong, out pose); }
        finally { this.tweenTime = clock; FrameVersion++; }
        return true;
    }

    internal void Eval(int id, double songTime, out TilePose pose)
    {
        if ((uint)id >= Count) throw new ArgumentOutOfRangeException(nameof(id));
        ref var memo = ref Slot(id);
        if (memo.Key == id + 1 && memo.Song == songTime && memo.Revision == Revision && memo.Frame == FrameVersion)
        {
            pose = memo.Pose;
            return;
        }
        if (serial != 0 && !capped)
        {
            ref var last = ref channelPages[(id >> 5) & 255][id & 31];
            if (last.Key == id + 1 && last.Serial == serial && last.Epoch == Revision - serial &&
                songTime >= last.Song && songTime < last.NextBoundary &&
                (!last.Arrived && !last.Departed || frames.Count == 0 ||
                    songTime <= frames[frames.Count - 1].Song))
            {
                Compose(id, -1, Clock(songTime), in last.Channels, out pose);
                goto Remember;
            }
        }
        Vector3 origin = new(x[id], y[id]), previous = origin, following = origin;
        if (applied && (animations.Count != 1 || baseAnimation.In == Arrival.Extend || baseAnimation.Out == Departure.Retract))
        {
            var anim = animations[StyleAt(id).Animation];
            if (anim.In == Arrival.Extend || anim.Out == Departure.Retract)
            {
                var t = Times(id, anim);
                if (anim.In == Arrival.Extend && id > 0 && songTime >= t.Appear)
                    previous = Neighbor(id - 1, t.Appear, -1);
                if (anim.Out == Departure.Retract && id + 1 < Count && songTime >= t.Disappear)
                    following = Neighbor(id + 1, t.Disappear, 1);
            }
        }
        Sample(id, songTime, Clock(songTime), origin, -1, previous, following, out pose, true);
    Remember:
        memo.Key = id + 1;
        memo.Song = songTime;
        memo.Frame = FrameVersion;
        memo.Revision = Revision;
        memo.Pose = pose;
    }

    // Resolve overlapping chains iteratively. Same-time ties run in increasing floor order.
    private Vector3 Neighbor(int first, double time, int step)
    {
        int last = first;
        double at = time;
        while ((uint)(last + step) < Count)
        {
            var anim = animations[StyleAt(last).Animation];
            var t = Times(last, anim);
            if (step < 0)
            {
                if (anim.In != Arrival.Extend || t.Appear > at) break;
                float duration = t.InDuration;
                double start = AnimationStart(t.Appear, ref duration);
                if (Past(at) >= start + duration) break;
                at = t.Appear;
            }
            else
            {
                if (anim.Out != Departure.Retract || t.Disappear >= at) break;
                at = t.Disappear;
            }
            last += step;
        }
        Vector3 resolved = new(x[last], y[last]);
        for (int i = last; ; i -= step)
        {
            if (i == first) at = time;
            else
            {
                int source = i - step;
                var t = Times(source, animations[StyleAt(source).Animation]);
                at = step < 0 ? t.Appear : t.Disappear;
            }
            Vector3 origin = new(x[i], y[i]);
            Sample(i, at, Past(at), origin, -1, step < 0 ? resolved : origin, step > 0 ? resolved : origin, out var pose);
            if (i == first) return pose.Position;
            resolved = pose.Position;
        }
    }

    internal void EvalCell(int region, int cell, double songTime, out TilePose pose)
    {
        ReadCell(region, cell, out var f);
        int w = regions[region].Width;
        Sample(f.Id, songTime, Clock(songTime), f.StartPos, (cell % w + cell / w) & 1, f.StartPos, f.StartPos, out pose);
        pose.Icon = f.Swirl ? FloorIcon.Swirl : FloorIcon.None;
        pose.RedSwirl = f.Swirl && f.CCW;
        pose.FlipIcon = f.Swirl && !f.CCW;
        if (!f.Landable)
        {
            pose.Position = f.StartPos;
            pose.Opacity = 0; pose.Body = pose.Top = pose.Bottom = false;
        }
    }

    private void Sample(int id, double song, double clock, Vector3 origin, int parity, Vector3 previous, Vector3 following, out TilePose pose, bool primary = false)
    {
        var a = StyleAt(id);
        var anim = parity < 0 && applied ? animations[a.Animation] : default;
        var times = applied && parity < 0 && (anim.In != Arrival.None || anim.Out != Departure.None) ? Times(id, in anim) : default;
        bool arrive = anim.In != Arrival.None && times.Appear <= song && Reached(id, times.Appear);
        bool depart = anim.Out != Departure.None && times.Disappear <= song && Reached(id, times.Disappear);
        bool cache = primary && serial != 0 && !capped && anim.In != Arrival.Extend && anim.Out != Departure.Retract &&
            (!arrive && !depart || frames.Count == 0 || song <= frames[frames.Count - 1].Song);
        ref var last = ref (cache ? ref channelPages[(id >> 5) & 255][id & 31] : ref uncached);
        bool arrived = arrive, departed = depart;
        // Appearances and departures write whole vectors between the ranges.
        bool brief = parity < 0 && serial > 4 && anim.In == Arrival.None && !depart, tried = false;
        int order = 0;
        State s;
        // A new animation boundary may precede a same-time range. Re-merge on that boundary.
        bool resume = cache && last.Key == id + 1 && last.Epoch == Revision - serial && song >= last.Song &&
            last.Arrived == arrive && last.Departed == depart;
    Resume:
        if (resume)
        {
            s = last.Channels;
            order = last.Order;
            // For large jumps, seek each applicable interval log instead of scanning unrelated commands.
            bool indexed = serial - last.Serial > 64;
            if (indexed && brief && !tried) goto Rebuild;
            if (indexed) Query(id, last.Serial);
            for (int i = last.Serial; indexed ? heapCount != 0 : i < serial; i++)
            {
                var cursor = indexed ? Pop() : journal[i];
                ref readonly var d = ref cursor.Range.Descriptor;
                if (id < d.Lo || id > d.Hi || (id - d.Lo) % d.Stride != 0 && d.Type != E.RecolorTrack) continue;
                double at = cursor.Current.Song;
                if (at > song || arrive && at <= times.Appear || depart && at <= times.Disappear) goto Rebuild;
                ApplyRange(ref s, cursor, id, parity, origin, ++order);
            }
            goto SampleChannels;
        }
    Rebuild:
        order = 0;
        s = default;
        s.X.Rest(origin.x); s.Y.Rest(origin.y); s.VectorX.Rest(origin.x); s.VectorY.Rest(origin.y);
        s.SX.Rest(a.Scale); s.SY.Rest(a.Scale); s.VectorSX.Rest(a.Scale); s.VectorSY.Rest(a.Scale);
        s.Rotation.Rest(a.Rotation); s.Alpha.Rest(parity < 0 ? a.Opacity : 1); s.ColorMix.Rest(1);
        s.Paint = paints[a.Paint]; s.Order = (100 + Count - id) * 5;
        s.Paint.Duration /= songPitch;
        s.Glow.Rest(s.Paint.Glow);
        s.Extend = -1;
        if (brief && !tried)
        {
            if (Recent(id, song, a, origin, ref s, ref order)) goto SampleChannels;
            tried = true;
            if (resume) goto Resume;
        }
        Vector3 random = default;
        if (randomIn.Count != 0) randomIn.TryGetValue(id, out random);
        Query(id);
        bool setup = anim.In != Arrival.None;
        while (heapCount > 0 || arrive || depart || setup)
        {
            // Stock hides the floor inside the arrival's scrub, after earlier scrubbed ranges.
            if (setup && (heapCount == 0 || !heap[0].Current.Scrub || !Precedes(in heap[0], id, floorOrder ? scrubTime : times.Appear)))
            {
                Setup(ref s, anim.In, origin, random, scrubTime / songPitch);
                setup = false;
                continue;
            }
            order++;
            bool outgoing = depart && (!arrive || times.Disappear < times.Appear);
            double animationTime = outgoing ? times.Disappear : times.Appear;
            if (heapCount > 0 && (!arrive && !depart || Precedes(in heap[0], id, animationTime)))
            {
                var cursor = Pop();
                if (cursor.Current.Song <= song) ApplyRange(ref s, cursor, id, parity, origin, order);
                else cache = false;
            }
            else
            {
                Animate(ref s, id, origin, outgoing ? following : previous, anim, times, outgoing, order, clock);
                if (outgoing) depart = false; else arrive = false;
            }
        }
    SampleChannels:
        if (cache && (last.Key != id + 1 || last.Serial != serial || last.Epoch != Revision - serial ||
            last.Arrived != arrived || last.Departed != departed || song < last.Song))
        {
            last.Key = id + 1;
            last.Epoch = Revision - serial;
            last.Serial = serial;
            last.Order = order;
            last.Arrived = arrived;
            last.Departed = departed;
            last.Channels = s;
            last.Song = song;
            last.NextBoundary = Math.Min(!arrived && anim.In != Arrival.None ? times.Appear : double.PositiveInfinity,
                !departed && anim.Out != Departure.None ? times.Disappear : double.PositiveInfinity);
        }
        Compose(id, parity, clock, in s, out pose);
    }

    // A seek from tile 0 scrubs in floor order. Every other pass runs by time, then floor.
    private bool Precedes(in Cursor cursor, int id, double time)
    {
        ref readonly var a = ref cursor.Current;
        int floor = commands[(int)cursor.Range.Descriptor.Key].FloorId;
        return floorOrder && a.Scrub && time <= scrubTime ? floor <= id : a.Song < time || a.Song == time && floor <= id;
    }

    private void Compose(int id, int parity, double clock, in State s, out TilePose pose)
    {
        Color color = Pixel(s.Paint, id, parity, unityTime, volume);
        if (s.ColorMix.Duration > 0) color = Color.LerpUnclamped(Pixel(s.OldPaint, id, parity, s.OldUnity, s.OldVolume), color, s.ColorMix.At(clock));
        uint bits = flags[id];
        var icon = (FloorIcon)((bits >> 16) & 31);
        if ((bits & (End | Custom)) == End) icon = FloorIcon.Portal;
        bool swirl = icon == FloorIcon.Swirl;
        bool ccw = (bits & Ccw) != 0;
        float arc = swirl ? (float)M((float)entryAngle[id], (float)exitAngle[id], ccw ? -1 : 1) : 0;
        float alpha = s.Alpha.At(clock);
        // Assign every field directly to avoid a 212-byte memset on every Compose call.
        pose.Position.x = Combined(s.X, s.VectorX, clock); pose.Position.y = Combined(s.Y, s.VectorY, clock); pose.Position.z = 0;
        pose.Euler.x = 0; pose.Euler.y = 0; pose.Euler.z = s.Rotation.At(clock);
        pose.Scale.x = Combined(s.SX, s.VectorSX, clock); pose.Scale.y = Combined(s.SY, s.VectorSY, clock); pose.Scale.z = 1;
        pose.Opacity = alpha; pose.Glow = s.Glow.At(clock); pose.Extend = s.Extend;
        pose.TextureScale = s.Paint.TextureScale; pose.IconAngle = 0; pose.IconScale = (bits & HideIcon) != 0 ? 0 : 1;
        pose.Flash = 0; pose.FlashColor = 0;
        pose.Color = color; pose.Shadow = s.Paint.Shadow; pose.IconColor = Color.white; pose.TopGlow = color; pose.BottomGlow = color;
        pose.UV2Offset = default;
        pose.Style = s.Paint.Style; pose.Icon = icon;
        pose.TextureId = Skin(s.Paint); pose.SpriteId = pose.IconId = pose.OutlineId = -1;
        pose.Order = s.Order; pose.SortingLayerId = 0; pose.Layer = 0;
        pose.Body = pose.Top = pose.Bottom = true; pose.Outline = s.Paint.Outline;
        pose.FlipIcon = swirl && ccw; pose.CustomIcon = (bits & Custom) != 0;
        pose.RedSwirl = swirl && (arc > 1e-6f || (bits & Mid) != 0) && arc < 3.1415918f;
        pose.GraySpeed = id <= currentId; pose.DontChangeSprite = true; pose.DisableGlow = false;
    }

    private bool Reached(int id, float time) => !capped || time < frontier || time == frontier && id < frontierId;

    internal void GetBounds(int first, int endExclusive, out Bounds swept, out double earliest, out double latest)
    {
        if (first < 0 || endExclusive <= first || endExclusive > Count) throw new ArgumentOutOfRangeException(nameof(first));
        var result = new VirtualBoundsSummary { Earliest = double.PositiveInfinity, Latest = double.NegativeInfinity };
        float lowX = x[first], highX = lowX, lowY = y[first], highY = lowY;
        float scale = 1, dimensions = 1, moveX = 0, moveY = 0, extraRadius = 0;
        bool unbounded = false, neighbor = false;
        int run = runIndex[first / Block];
        for (int i = first; i < endExclusive; i++)
        {
            while (run + 1 < runs.Count && runs[run + 1].First <= i) run++;
            var a = applied ? runs[run] : initial;
            var anim = animations[a.Animation];
            var times = applied ? Times(i, anim) : default;
            lowX = Math.Min(lowX, x[i]); highX = Math.Max(highX, x[i]);
            lowY = Math.Min(lowY, y[i]); highY = Math.Max(highY, y[i]);
            scale = Math.Max(scale, Math.Abs(a.Scale));
            dimensions = Math.Max(dimensions, Math.Max(Math.Abs(a.Length), Math.Abs(a.Width)));
            if ((flags[i] & HasHold) != 0) extraRadius = Math.Max(extraRadius, Math.Abs(holds[holdIndex[i]].Distance * tileSize));
            if ((flags[i] & Free) != 0)
            {
                var r = regions[regionIndex[i]];
                extraRadius = Math.Max(extraRadius, (r.Width + r.Height + Math.Abs(r.Offset.x) + Math.Abs(r.Offset.y)) *
                    Math.Abs(tileSize * a.Radius));
                unbounded = true;
            }
            if (anim.In is Arrival.Assemble or Arrival.Assemble_Far or Arrival.Drop or Arrival.Rise ||
                anim.Out is Departure.Scatter or Departure.Scatter_Far) extraRadius = Math.Max(extraRadius, 32);
            if (anim.In == Arrival.Extend && i > 0 || anim.Out == Departure.Retract && i + 1 < Count)
                neighbor = true;
            if (anim.In == Arrival.Fade && anim.Out == Departure.Fade && times.Disappear < times.Appear)
                unbounded = true;
            result.Earliest = Math.Min(result.Earliest, anim.In == Arrival.Fade ? times.Appear : double.NegativeInfinity);
            // The tween starts on the first frame after its threshold, so it can end late.
            result.Latest = Math.Max(result.Latest, anim.Out == Departure.Fade ? times.Disappear +
                (times.OutDuration + .5) * songPitch : double.PositiveInfinity);
        }
        if (neighbor)
        {
            lowX = chartMinX; highX = chartMaxX; lowY = chartMinY; highY = chartMaxY;
            extraRadius = Math.Max(extraRadius, 32);
        }
        foreach (var d in descriptors)
        {
            if (d.Type != E.MoveTrack || !neighbor && (d.Hi < first || d.Lo >= endExclusive)) continue;
            if ((d.Mask & 8) != 0) unbounded = true;
            if ((d.Mask & 1) != 0)
            {
                if (float.IsFinite(d.Offset.x)) moveX = Math.Max(moveX, Math.Abs(d.Offset.x));
                if (float.IsFinite(d.Offset.y)) moveY = Math.Max(moveY, Math.Abs(d.Offset.y));
            }
            if ((d.Mask & 4) != 0)
            {
                if (float.IsFinite(d.Scale.x)) scale = Math.Max(scale, Math.Abs(d.Scale.x));
                if (float.IsFinite(d.Scale.y)) scale = Math.Max(scale, Math.Abs(d.Scale.y));
            }
        }
        float padding = extraRadius + 8f * tileSize * scale * dimensions;
        float dx = padding + moveX * 4f, dy = padding + moveY * 4f;
        result.Swept.SetMinMax(new Vector3(lowX - dx, lowY - dy, -padding), new Vector3(highX + dx, highY + dy, padding));
        swept = result.Swept;
        earliest = unbounded ? double.NegativeInfinity : result.Earliest;
        latest = unbounded ? double.PositiveInfinity : result.Latest;
    }
}
