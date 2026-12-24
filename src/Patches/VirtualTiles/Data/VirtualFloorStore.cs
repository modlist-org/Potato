using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ADOFAI;
using DG.Tweening;
using UnityEngine;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed partial class VirtualFloorStore : IDisposable
{
    private const double P = 3.1415927410125732, T = 6.2831854820251465;
    private const uint Ccw = 1, Mid = 2, Turn = 4, Swirl = 8, Three = 16, Auto = 32, ShouldAuto = 64,
        Status = 128, Safe = 256, HideJudgment = 512, HideIcon = 1024, Stick = 2048, Custom = 4096,
        Conditional = 8192, Free = 16384, End = 32768, HasHold = 1u << 28, HasExtra = 1u << 29,
        HasTaps = 1u << 30, Hit = 1u << 31;
    private const int Block = 4096;
    private double[] entryAngle, exitAngle, angleLength, entryTime, entryBeat;
    private float[] x, y, offsetX, offsetY, speed, angles;
    private uint[] flags;
    private ulong[] twirl;
    private int[] rank, runIndex;
    private float tileSize, bpm, songPitch = 1, effectPitch;
    private bool applied;
    private struct Extra { internal float Beats, Correction; internal int Ticks; }
    private struct Appearance
    {
        internal int First, Parts, Paint, Animation;
        internal float Scale, Opacity, Rotation, Margin, Radius, Length, Width;
        internal Ease Ease;
        internal EasePartBehavior Behavior;
        internal bool Stick;
    }
    private Appearance initial = new() { Scale = 1, Opacity = 1, Margin = 1, Radius = 1, Length = 1,
        Width = 1, Ease = Ease.Linear, Parts = 1, Stick = true };
    private readonly RefList<Appearance> runs = new();
    private static void Trim(RefList<Appearance> list, int count) => list.Trim(count);
    private readonly List<VirtualHoldRecord> holds = new();
    private readonly List<VirtualSoundRecord> sounds = new();
    private readonly List<VirtualHoldSoundRecord> holdSounds = new();
    private readonly List<VirtualRegionRecord> regions = new();
    private readonly List<VirtualCheckpointRecord> checkpoints = new();
    private readonly SortedList<int, int> holdIndex = new(), taps = new(), regionIndex = new(), icons = new(),
        checkpointIndex = new();
    private readonly SortedList<int, Extra> extra = new();
    internal IReadOnlyList<VirtualSoundRecord> Sounds => sounds;
    internal IReadOnlyList<VirtualHoldSoundRecord> HoldSounds => holdSounds;
    internal IReadOnlyList<VirtualHoldRecord> Holds => holds;
    internal IReadOnlyList<VirtualRegionRecord> Regions => regions;
    internal IReadOnlyList<VirtualCheckpointRecord> Checkpoints => checkpoints;
    internal VirtualAudioScheduleSummary AudioSummary => new() { Sounds = sounds.Count, HoldSounds = holdSounds.Count,
        Holds = holds.Count, Regions = regions.Count };
    internal int Count { get; private set; }
    internal float[] Angles => angles;
    internal string LegacyPath;
    internal float HighestBPM { get; private set; }
    internal float HighestEffectBPM { get; private set; }
    internal int MaxPlanets { get; private set; }
    internal int PlayerHitCount { get; private set; }
    internal long DenseBytes => Count * 64L + angles.LongLength * 4L + twirl.LongLength * 8L;

    internal VirtualFloorStore(ChartDraft draft)
    {
        angles = draft.Angles;
        LegacyPath = draft.LegacyPath;
        int n = Count = checked(angles.Length + 1);
        twirl = draft.TwirlBits;
        if (draft.Extensions != null)
        {
            n = checked(((n - 1) / Block + 1) * Block);
            Array.Resize(ref twirl, n / 64);
        }
        flags = new uint[n];
        if (draft.Extensions == null)
            for (int i = 0; i < Count; i++)
                if (VirtualRegionRecord.Contains(draft.Presence, i)) flags[i] = Swirl;
        foreach (var pair in draft.Mixed)
            if ((uint)pair.Key < n) rows.Add(new Row { Id = pair.Key, Type = E.Twirl, Ordinal = pair.Value });
        rank = new int[(n + Block - 1L) / Block];
        runIndex = new int[rank.Length];
        entryAngle = new double[n]; exitAngle = new double[n]; angleLength = new double[n];
        entryTime = new double[n]; entryBeat = new double[n];
        x = new float[n]; y = new float[n]; offsetX = new float[n]; offsetY = new float[n]; speed = new float[n];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double M(double a, double b, int sign)
    {
        double delta = (b - a) * sign;
        if (delta <= -T || delta >= T) delta %= T;
        // Keep the original add even for positive deltas: it rounds before the remainder.
        delta += T;
        return delta < T ? delta : delta == 2 * T ? 0 : delta - T;
    }
    private static Vector2 Direction(double angle) => new((float)Math.Cos((float)angle - (float)P / 2f),
        (float)Math.Sin((float)angle + (float)P / 2f));

    internal void BuildPath(float tileSize)
    {
        if (!float.IsFinite(tileSize) || tileSize <= 0) throw new ArgumentOutOfRangeException(nameof(tileSize));
        SetSteps(tileSize);
        applied = false;
        ClearTables();
        PathFrom(0, default);
    }

    private void SetSteps(float size)
    {
        if (tileSize == size && steps != null) return;
        tileSize = size;
        steps ??= new Step[361];
        for (int i = 0; i < steps.Length; i++)
        {
            double z = (0f - i + 90f) * ((float)P / 180f);
            steps[i] = new Step { X = (float)(Math.Sin(z) * size), Y = (float)(Math.Cos(z) * size),
                Exit = z, Entry = (z + P) % T };
        }
    }

    private void PathFrom(int start, CancellationToken token)
    {
        if (start == 0)
        {
            x[0] = y[0] = 0;
            entryAngle[0] = 4.71238899230957;
        }
        float px = start == 0 ? 0 : rawX[start], py = start == 0 ? 0 : rawY[start];
        for (int i = start; i < Count; i++)
        {
            if ((i & (Block - 1)) == 0) token.ThrowIfCancellationRequested();
            if (rawX != null) { rawX[i] = px; rawY[i] = py; }
            else
            {
                x[i] = px; y[i] = py;
                speed[i] = 1;
                offsetX[i] = offsetY[i] = 0;
                entryTime[i] = entryBeat[i] = 0;
            }
            flags[i] = presence == null ? flags[i] & Swirl :
                VirtualRegionRecord.Contains(presence, i) ? Swirl : 0;
            if (i == Count - 1)
            {
                exitAngle[i] = entryAngle[i] + P;
                if (i != start || start == 0) entryBeat[i] = 0;
            }
            else
            {
                float d = angles[i];
                int slot = (int)d;
                if (LegacyPath == null && (uint)slot < 361 && d == slot)
                {
                    ref var step = ref steps[slot];
                    exitAngle[i] = step.Exit;
                    entryAngle[i + 1] = step.Entry;
                    px += step.X;
                    py += step.Y;
                }
                else
                {
                    if (d == 999f) flags[i] |= Mid;
                    double z = exitAngle[i] = LegacyPath != null ? FloorHelper.PathIdToRadians(LegacyPath[i], entryAngle[i], true) :
                        d == 999f ? (float)entryAngle[i] : (0f - d + 90f) * ((float)P / 180f);
                    px += (float)(Math.Sin(z) * tileSize);
                    py += (float)(Math.Cos(z) * tileSize);
                    entryAngle[i + 1] = (z + P) % T;
                }
            }
            if (rawX == null || i == 0 || i == Count - 1)
                Length(i, M(entryAngle[i], exitAngle[i], 1), 0);
        }
    }

    private void ClearTables()
    {
        runs.Clear(); holds.Clear(); sounds.Clear(); holdSounds.Clear(); regions.Clear(); checkpoints.Clear();
        holdIndex.Clear(); taps.Clear(); regionIndex.Clear(); icons.Clear(); checkpointIndex.Clear(); extra.Clear();
        ClearEvents();
        ResetTracks();
        PlayerHitCount = 0;
        HighestBPM = HighestEffectBPM = 0;
        MaxPlanets = 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Length(int id, double m, int hold)
    {
        if (m <= 1E-06 || m >= 6.283184307179586)
        {
            if ((flags[id] & Mid) != 0) m = 0;
            else { m = T; flags[id] |= Turn; }
        }
        else flags[id] &= ~Turn;
        if (hold > 0) m += (float)(hold * 2) * (float)P;
        angleLength[id] = m;
    }

    internal void SetGameWorld(bool gameWorld)
    {
        ref uint last = ref flags[Count - 1];
        uint updated = gameWorld && Count > 1 ? last | End : last & ~End;
        if (last == updated) return;
        last = updated;
        Revision++;
    }

    internal void Apply(float bpm, float songPitch, float effectPitch, float adjustedTicks, double crotchetAtStart)
    {
        if (tileSize == 0 || !(bpm > 0 && songPitch > 0 && effectPitch > 0) ||
            !float.IsFinite(bpm) || !float.IsFinite(songPitch) || !float.IsFinite(effectPitch))
            throw new InvalidOperationException("Invalid virtual path or clock");
        if (applied)
        {
            bool end = (flags[Count - 1] & End) != 0;
            BuildPath(tileSize);
            SetGameWorld(end);
        }
        ApplyFrom(0, bpm, songPitch, effectPitch, adjustedTicks, crotchetAtStart, default);
        CompileEvents();
        // Residents may have sampled the path before timing and events were applied.
        Revision++;
    }

    private void ApplyFrom(int start, float bpm, float songPitch, float effectPitch,
        float adjustedTicks, double crotchetAtStart, CancellationToken token)
    {
        applied = true;
        this.bpm = bpm;
        this.songPitch = songPitch;
        this.effectPitch = effectPitch;
        var persistent = initial;
        var carry = default(Vector2);
        var pending = default(Vector2);
        var radius = default(Vector2);
        var changes = new List<SpeedEventAggregator.Change>();
        uint state = 0;
        int cursor = RowStart(start);
        float incoming = 1;
        bool previousSpeed = false, revert = false;
        if (start > 0)
        {
            ref var b = ref boundaries[start / Block];
            persistent = b.Style; carry = b.Carry; pending = b.Pending; radius = b.Radius;
            state = b.State; incoming = b.Incoming; previousSpeed = b.Speed; revert = b.Revert;
        }
        float padding = 0, minX = 0, minY = 0, maxX = 0, maxY = 0;
        var pathX = rawX ?? x;
        var pathY = rawY ?? y;
        for (int i = start; i < Count; i++)
        {
            if ((i & (Block - 1)) == 0)
            {
                token.ThrowIfCancellationRequested();
                if (boundaries != null)
                    SaveBoundary(i, persistent, carry, pending, radius, state, incoming, previousSpeed, revert);
            }
            if (i != 0 && !revert && persistent.Radius == 1 && earlier.Count == 0 &&
                (cursor == rows.Count || rows[cursor].Id > i))
            {
                int stop = Math.Min(Count - i, 256 - (i & 255)) + i;
                if (cursor < rows.Count) stop = Math.Min(stop, rows[cursor].Id);
                if ((i & (Block - 1)) == 0)
                {
                    rank[i / Block] = PlayerHitCount;
                    runIndex[i / Block] = runs.Count - 1;
                }
                if (!editing || (i & 255) == 0)
                {
                    if (editing)
                    {
                        float size = Math.Abs(persistent.Scale) * Math.Max(1, Math.Max(Math.Abs(persistent.Length), Math.Abs(persistent.Width)));
                        padding = 8f * tileSize * Math.Max(1, size);
                    }
                    minX = minY = float.PositiveInfinity;
                    maxX = maxY = float.NegativeInfinity;
                }
                float dx = carry.x + radius.x, dy = carry.y + radius.y;
                uint stick = persistent.Stick ? Stick : 0;
                int hits = PlayerHitCount;
                for (; i < stop; i++)
                {
                    state ^= (uint)(twirl[i >> 6] >> i) & Ccw;
                    uint bits = flags[i] | state | stick;
                    if ((bits & Swirl) != 0) bits |= (uint)FloorIcon.Swirl << 16;
                    flags[i] = bits;
                    if ((bits & (Mid | ShouldAuto)) == 0) hits++;
                    speed[i] = incoming;
                    offsetX[i] = dx;
                    offsetY[i] = dy;
                    float fx = x[i] = (pathX[i] + carry.x) + radius.x;
                    float fy = y[i] = (pathY[i] + carry.y) + radius.y;
                    if (!float.IsFinite(fx) || !float.IsFinite(fy)) throw new FormatException("Invalid position");
                    if (fx < minX) minX = fx;
                    if (fx > maxX) maxX = fx;
                    if (fy < minY) minY = fy;
                    if (fy > maxY) maxY = fy;
                }
                i--;
                PlayerHitCount = hits;
                if (minX < chartMinX) chartMinX = minX;
                if (maxX > chartMaxX) chartMaxX = maxX;
                if (minY < chartMinY) chartMinY = minY;
                if (maxY > chartMaxY) chartMaxY = maxY;
                HighestEffectBPM = Math.Max(HighestEffectBPM, incoming * bpm * effectPitch);
                if (editing && ((i & 255) == 255 || i == Count - 1))
                    leaves[i >> 8].SetMinMax(new Vector3(minX - padding, minY - padding, -padding),
                        new Vector3(maxX + padding, maxY + padding, padding));
                continue;
            }
            if (rawX != null) { x[i] = rawX[i]; y[i] = rawY[i]; }
            if (VirtualRegionRecord.Contains(twirl, i)) state ^= Ccw;
            int first = cursor;
            while (cursor < rows.Count && rows[cursor].Id == i) cursor++;
            carry += pending;
            pending = default;
            Vector2 local = carry;
            var current = persistent;
            bool hasSpeed = false;
            if (first < cursor)
            {
                changes.Clear();
                for (int k = first; k < cursor; k++)
                {
                    var row = rows[k];
                    if (row.Type is E.PositionTrack or E.Twirl) continue;
                    var e = sources[row.Index];
                    if (!e.active) continue;
                    if (row.Type == E.SetSpeed)
                    {
                        bool absolute = e.Get<SpeedType>("speedType") == SpeedType.Bpm;
                        changes.Add(new SpeedEventAggregator.Change(e.GetFloat("angleOffset"), absolute,
                            e.GetFloat(absolute ? "beatsPerMinute" : "bpmMultiplier")));
                    }
                }
                if (changes.Count != 0)
                {
                    float arc = Math.Abs(entryAngle[i] - exitAngle[i]) < .001 ? 360f :
                        (float)M(entryAngle[i], exitAngle[i], (state & Ccw) == 0 ? 1 : -1) * 57.29578f;
                    if (!SpeedEventAggregator.TryAggregate(changes, bpm, incoming, arc, out speed[i], out var outgoing))
                        speed[i] = ResolveSpeed(changes, incoming, arc, out outgoing);
                    // Stock float products can reach +Infinity: zero beat time until an absolute BPM resets it.
                    if (!(speed[i] > 0 && outgoing > 0))
                        throw new FormatException("Invalid speed at " + i);
                    incoming = outgoing;
                    hasSpeed = true;
                }
            }
            if (!hasSpeed) speed[i] = incoming;
            for (int k = first; k < cursor; k++)
            {
                var row = rows[k];
                if (row.Type == E.Twirl) continue;
                if (row.Type == E.PositionTrack)
                {
                    ApplyPosition(positions[row.Index], i, ref carry, ref local, ref persistent, ref current);
                    continue;
                }
                LevelEvent e = sources[row.Index];
                if (e.active) ApplyRow(e, ref state, ref persistent, ref current, ref pending);
            }
            flags[i] |= state | (current.Stick ? Stick : 0);
            // Stock builds the grid from all rows, but only active rows affect timing.
            for (int k = first; k < cursor; k++)
                if (rows[k].Type is >= E.FreeRoam and <= E.FreeRoamWarning && i + 1 < Count)
                    Region(sources[rows[k].Index], ref current);
            if (i == 0 || first != cursor || revert)
            {
                current.First = i;
                runs.Add(current);
                revert = first != cursor;
            }
            if (earlier.Count != 0 && earlier.ContainsKey(i)) earlier[i] = new Vector2(x[i], y[i]);
            if (current.Radius != 1f) radius += Direction(entryAngle[i]) * ((0f - (current.Radius - 1f)) * tileSize);
            offsetX[i] = local.x + radius.x;
            offsetY[i] = local.y + radius.y;
            x[i] = (x[i] + local.x) + radius.x;
            y[i] = (y[i] + local.y) + radius.y;
            if (!float.IsFinite(x[i]) || !float.IsFinite(y[i])) throw new FormatException("Invalid position");
            if (editing)
            {
                if ((i & 255) == 0)
                {
                    minX = maxX = x[i]; minY = maxY = y[i];
                    padding = 0;
                }
                if (i == start || first != cursor || (i & 255) == 0 || runs[runs.Count - 1].First == i)
                {
                    float size = Math.Abs(current.Scale) * Math.Max(1, Math.Max(Math.Abs(current.Length), Math.Abs(current.Width)));
                    if (!float.IsFinite(size) || !float.IsFinite(current.Rotation) || !float.IsFinite(current.Opacity))
                        throw new FormatException("Invalid editor transform");
                    padding = Math.Max(padding, 8f * tileSize * Math.Max(1, size));
                }
                if (x[i] < minX) minX = x[i];
                if (x[i] > maxX) maxX = x[i];
                if (y[i] < minY) minY = y[i];
                if (y[i] > maxY) maxY = y[i];
                if ((i & 255) == 255 || i == Count - 1)
                    leaves[i >> 8].SetMinMax(new Vector3(minX - padding, minY - padding, -padding),
                        new Vector3(maxX + padding, maxY + padding, padding));
            }
            if (i == 0) { chartMinX = chartMaxX = x[i]; chartMinY = chartMaxY = y[i]; }
            else
            {
                if (x[i] < chartMinX) chartMinX = x[i];
                if (x[i] > chartMaxX) chartMaxX = x[i];
                if (y[i] < chartMinY) chartMinY = y[i];
                if (y[i] > chartMaxY) chartMaxY = y[i];
            }
            if (first != cursor || previousSpeed || (i > 0 && (flags[i - 1] & HasHold) != 0))
                SetIcon(i, first, cursor, previousSpeed);
            else if ((flags[i] & Swirl) != 0) flags[i] |= (uint)FloorIcon.Swirl << 16;
            previousSpeed = hasSpeed;
            if ((i & (Block - 1)) == 0)
            {
                rank[i / Block] = PlayerHitCount;
                runIndex[i / Block] = runs.Count - 1;
            }
            if (IsPlayerHit(i)) PlayerHitCount++;
            HighestEffectBPM = Math.Max(HighestEffectBPM, speed[i] * bpm * effectPitch);
        }
        Timing(start, adjustedTicks, crotchetAtStart, token);
    }

    // A later absolute BPM can supersede an otherwise invalid multiplier at the same offset.
    private float ResolveSpeed(List<SpeedEventAggregator.Change> changes, float incoming, float arc, out float outgoing)
    {
        var offsets = new SortedList<float, List<SpeedEventAggregator.Change>>();
        foreach (var change in changes)
        {
            if (!float.IsFinite(change.Offset) || !float.IsFinite(change.Value))
                throw new FormatException("Invalid speed input");
            if (!offsets.TryGetValue(change.Offset, out var group))
                offsets.Add(change.Offset, group = new List<SpeedEventAggregator.Change>());
            group.Add(change);
        }
        float seconds = offsets.Keys[0] / 180f * (60f / (bpm * incoming));
        outgoing = incoming;
        bool adjusted = false;
        for (int i = 0; i < offsets.Count; i++)
        {
            float angle = offsets.Keys[i], nextAngle = i + 1 < offsets.Count ? offsets.Keys[i + 1] : 0;
            if (nextAngle == 0) nextAngle = arc;
            float rate = bpm * outgoing;
            foreach (var change in offsets.Values[i]) rate = change.IsBpm ? change.Value : rate * change.Value;
            seconds += (nextAngle - angle) / 180f * (60f / rate);
            adjusted |= angle > 0 && angle <= arc;
            outgoing = rate / bpm;
        }
        return adjusted ? 60f / seconds * (arc / 180f) / bpm : outgoing;
    }

    private void ApplyRow(LevelEvent e, ref uint state, ref Appearance carry, ref Appearance a, ref Vector2 pending)
    {
        int i = e.floor;
        switch (e.eventType)
        {
            case E.MultiPlanet:
                uint planets = e.GetInt("planets") > 2 ? Three : 0;
                state = (state & ~Three) | planets;
                if (i > 0 && (flags[i - 1] & Mid) != 0) flags[i - 1] = (flags[i - 1] & ~Three) | planets;
                if (planets != 0) MaxPlanets = 3;
                break;
            case E.Hold:
                int duration = e.GetInt("duration");
                if (duration < 0) { flags[i] &= ~HasHold; break; }
                double moved = M(entryAngle[i], exitAngle[i], (state & Ccw) == 0 ? 1 : -1);
                float distance = Math.Abs(moved) < 1e-5 || Math.Abs(moved - Math.PI * 2) < 1e-5 ? 0 :
                    checked(duration * 2 + 1) * (e.Get("distanceMultiplier", 100) / 100f);
                pending = Direction(exitAngle[i]) * (distance * tileSize);
                flags[i] |= HasHold;
                var hold = new VirtualHoldRecord { Id = i, Length = duration, Distance = distance,
                    Landing = e.GetBool("landingAnimation") };
                if (holdIndex.TryGetValue(i, out int old)) holds[old] = hold;
                else { holdIndex.Add(i, holds.Count); holds.Add(hold); }
                break;
            case E.Pause:
            case E.FreeRoam:
                bool free = e.eventType == E.FreeRoam;
                int length = free ? e.GetInt("duration") : 0;
                if (free && length >= 2) carry.Opacity = 0;
                if (i + 1 == Count || (free ? length < 2 : (flags[i] & Mid) != 0)) break;
                if (!extra.TryGetValue(i, out var ex)) ex.Correction = -1;
                if (rawX != null) Length(i, M(entryAngle[i], exitAngle[i], 1), 0);
                double q = angleLength[i] / P;
                ex.Beats += free ? (float)Math.Max(q, length - q) : e.GetFloat("duration");
                ex.Ticks = e.GetInt("countdownTicks");
                if (e.TryGet<AngleCorrectionDirection>("angleCorrectionDir", out var correction)) ex.Correction = (float)correction;
                flags[i] |= HasExtra;
                extra[i] = ex;
                break;
            case E.Multitap:
                flags[i] |= HasTaps;
                taps[i] = e.GetInt("taps");
                break;
            case E.SetConditionalEvents: flags[i] |= Conditional; break;
            case E.AutoPlayTiles:
                state &= ~(Auto | ShouldAuto | Status);
                if (e.GetBool("enabled")) state |= Auto | ShouldAuto;
                if (e.GetBool("showStatusText")) state |= Status;
                if (e.TryGet<bool>("safetyTiles", out bool safe)) state = safe ? state | Safe : state & ~Safe;
                break;
            case E.Hide:
                state &= ~(HideIcon | HideJudgment);
                if (e.GetBool("hideTileIcon")) state |= HideIcon;
                if (e.GetBool("hideJudgment")) state |= HideJudgment;
                break;
            case E.ScaleMargin: a.Margin = carry.Margin = e.GetFloat("scale") / 100f; break;
            case E.ScaleRadius: a.Radius = carry.Radius = e.GetFloat("scale") / 100f; break;
            case E.TileDimensions:
                a.Length = carry.Length = e.GetFloat("length") / 100f;
                a.Width = carry.Width = e.GetFloat("width") / 100f;
                break;
            case E.SetPlanetRotation:
                a.Ease = carry.Ease = e.Get<Ease>("ease");
                a.Parts = carry.Parts = e.GetInt("easeParts");
                a.Behavior = carry.Behavior = e.Get<EasePartBehavior>("easePartBehavior");
                break;
            case E.SetHitsound:
                var sound = new VirtualSoundRecord { Id = i, GameSound = e.Get<GameSound>("gameSound"),
                    HitSound = e.Get<HitSound>("hitsound"), Volume = e.GetInt("hitsoundVolume") / 100f };
                if (sounds.Count > 0 && sounds[sounds.Count - 1].Id == i) sounds[sounds.Count - 1] = sound;
                else sounds.Add(sound);
                break;
            case E.SetHoldSound:
                if (holdSounds.Count != 0 && holdSounds[holdSounds.Count - 1].Id == i) break;
                holdSounds.Add(new VirtualHoldSoundRecord { Id = i, Start = e.Get<HoldStartSound>("holdStartSound"),
                    Loop = e.Get<HoldLoopSound>("holdLoopSound"), End = e.Get<HoldEndSound>("holdEndSound"),
                    Mid = e.Get<HoldMidSound>("holdMidSound"), MidType = e.Get<HoldMidSoundType>("holdMidSoundType"),
                    Timing = e.Get<HoldMidSoundTimingRelativeTo>("holdMidSoundTimingRelativeTo"),
                    Delay = e.GetFloat("holdMidSoundDelay") * (60f / (bpm * effectPitch * speed[i])),
                    Volume = e.GetInt("holdSoundVolume") / 100f });
                break;
            case E.Checkpoint:
                int offset = e.TryGet<int>("tileOffset", out var t) ? Math.Min(Count - 2 - i, Math.Max(-i, t)) : 0;
                flags[i] |= Hit;
                checkpointIndex[i] = checkpoints.Count;
                checkpoints.Add(new VirtualCheckpointRecord { Id = i, Offset = offset, ScrubFourBack = e.GetBool("scrubFourBack") });
                break;
            case E.AnimateTrack: case E.ChangeTrack: case E.ColorTrack:
                TrackChange(e, ref carry, ref a);
                break;
        }
    }

    private void Region(LevelEvent e, ref Appearance a)
    {
        int id = e.floor;
        var size = e.Get<Vector2>("size");
        if (e.eventType == E.FreeRoam)
        {
            int d = e.GetInt("duration");
            if (d < 2) return;
            int w = checked((int)size.x), h = checked((int)size.y);
            if (w <= 0 || h <= 0 || (long)w * h > 16777216) throw new FormatException("Invalid freeroam size");
            flags[id] |= Free;
            a.Opacity = 0;
            regionIndex[id] = regions.Count;
            regions.Add(new VirtualRegionRecord { Id = id, Width = w, Height = h, Duration = d,
                OutTime = Math.Min(d - 1, e.GetInt("outTime")), OutEase = e.Get<Ease>("outEase"),
                Offset = e.Get<Vector2>("positionOffset"), MoveCam = e.Get("outCam", true),
                OnBeat = e.Get("hitsoundOnBeats", HitSound.None), OffBeat = e.Get("hitsoundOffBeats", HitSound.None) });
            return;
        }
        if (!regionIndex.TryGetValue(id, out int index)) return;
        var r = regions[index];
        int area = r.Width * r.Height;
        var p = e.Get<Vector2>("position");
        bool remove = e.eventType == E.FreeRoamRemove;
        int width = remove ? checked((int)size.x) : 1, height = remove ? checked((int)size.y) : 1;
        if (width <= 0 || height <= 0 || (long)width * height > 16777216) throw new FormatException("Invalid region edit");
        int words = (area + 63) >> 6;
        var bits = remove ? r.Removed ??= new ulong[words] :
            e.eventType == E.FreeRoamTwirl ? r.Swirl ??= new ulong[words] : r.Warning ??= new ulong[words];
        for (int j = 0; j < height; j++)
        for (int i = 0; i < width; i++)
        {
            int cell = checked(((int)p.y + j) * r.Width + (int)p.x + i);
            if (cell < 0) throw new FormatException("Negative freeroam cell");
            if (cell < area) bits[cell >> 6] |= 1UL << cell;
        }
        regions[index] = r;
    }

    private void SetIcon(int i, int first, int end, bool previousSpeed)
    {
        var icon = ChooseIcon(i, first, end, previousSpeed, E.None, out var type, out bool custom);
        int raw = (int)type;
        if ((uint)raw >= 127) { icons[i] = raw; raw = 127; }
        flags[i] = (flags[i] & ~(Custom | 0xfffu << 16)) |
            (custom ? Custom : 0) | (uint)icon << 16 | (uint)raw << 21;
    }

    private FloorIcon ChooseIcon(int i, int first, int end, bool previousSpeed, E filter, out E eventIcon, out bool custom)
    {
        eventIcon = E.None;
        custom = false;
        bool match = false;
        FloorIcon icon = FloorIcon.None;
        E type = E.None;
        int priority = 0;
        bool specific = false;
        for (int j = first; j < end; j++)
        {
            var row = rows[j];
            if (row.Type is not (E.Twirl or E.PositionTrack) && !sources[row.Index].active) continue;
            if (row.Type == E.SetFloorIcon)
            {
                Enum.TryParse(sources[row.Index].Get<CustomFloorIcon>("icon").ToString(), out icon);
                custom = true;
                return icon;
            }
            if (priority == 2) continue;
            match |= row.Type == filter;
            if (type == E.None) { type = row.Type; icon = FloorIcon.Vfx; }
            switch (row.Type)
            {
                case E.Checkpoint when priority < 1: icon = FloorIcon.Checkpoint; priority = 1; break;
                case E.Checkpoint: continue;
                case E.Twirl: icon = FloorIcon.Swirl; priority = 2; break;
                case E.SetSpeed:
                    icon = SpeedIcon(i);
                    priority = icon == FloorIcon.SameSpeed ? 0 : 2;
                    break;
                case E.Hold: icon = (flags[i] & HasHold) != 0 && holds[holdIndex[i]].Length == 0 ?
                        FloorIcon.HoldArrowShort : FloorIcon.HoldArrowLong; break;
                case E.MultiPlanet: icon = (flags[i] & Three) == 0 ? FloorIcon.MultiPlanetTwo :
                        i == 0 || (flags[i - 1] & Three) == 0 ? FloorIcon.MultiPlanetThreeMore : FloorIcon.MultiPlanetThreeLess;
                    break;
                default: specific |= type != row.Type; continue;
            }
            specific = true;
        }
        if (type == E.None && (flags[i] & Swirl) != 0)
        {
            icon = FloorIcon.Swirl; priority = 2; match = filter == E.Twirl;
        }
        if (priority < 2 && previousSpeed)
        {
            match |= filter == E.SetSpeed;
            var prev = SpeedIcon(i);
            if (prev != FloorIcon.SameSpeed) icon = prev;
        }
        if (!specific && type != E.None)
        {
            icon = FloorIcon.Vfx;
            eventIcon = type;
        }
        if (filter != E.None)
        {
            icon = match ? FloorIcon.Vfx : FloorIcon.None;
            eventIcon = match ? filter : E.None;
        }
        if (i > 0 && (flags[i - 1] & HasHold) != 0 && icon is FloorIcon.None or FloorIcon.Vfx)
            icon = holds[holdIndex[i - 1]].Length == 0 ? FloorIcon.HoldReleaseShort : FloorIcon.HoldReleaseLong;
        return icon;
    }

    private FloorIcon SpeedIcon(int id)
    {
        float prev = id == 0 ? 1 : speed[id - 1];
        float delta = (speed[id] - prev) / prev, diff = Math.Abs(delta);
        return diff <= .05f ? FloorIcon.SameSpeed :
            delta > 0 ? diff < 1.05f ? FloorIcon.Rabbit : FloorIcon.DoubleRabbit :
            1f - diff > .45f ? FloorIcon.Snail : FloorIcon.DoubleSnail;
    }

    internal E EventIcon(int id)
    {
        int value = (int)(flags[id] >> 21) & 127;
        return (E)(value == 127 ? icons[id] : value);
    }

    // Mods can change a resident's tempo and ask the maker to recalculate the full timeline.
    internal bool ImportTiming(List<scrFloor> residents, float ticks, double crotchet)
    {
        bool changed = false;
        foreach (var floor in residents)
        {
            int i = floor.seqID;
            if ((uint)i >= Count || floor.speed == speed[i] || !float.IsFinite(floor.speed) || floor.speed <= 0) continue;
            changed = true;
            speed[i] = floor.speed;
            if (extra.TryGetValue(i, out var pause) && float.IsFinite(floor.extraBeats) && floor.extraBeats >= 0)
            {
                pause.Beats = floor.extraBeats;
                extra[i] = pause;
            }
            if (holdIndex.TryGetValue(i, out int index) && floor.holdLength >= 0)
            {
                var hold = holds[index];
                hold.Length = floor.holdLength;
                holds[index] = hold;
            }
        }
        if (!changed) return false;
        HighestBPM = 0;
        Timing(0, ticks, crotchet, default);
        for (int i = 0; i < commands.Count; i++)
        {
            var e = commands[i];
            int id = e.FloorId;
            e.StartTime = entryTime[id] + e.DegreeOffset * ((float)P / 180f) / (float)P * (60f / (bpm * speed[id]));
            commands[i] = e;
        }
        timed.Sort(TimeOrder);
        BuildStreams();
        Revision++;
        return true;
    }

    // The deltas are independent. Keep both prefix sums in chart order, including the
    // separate hold and pause additions, so an edit and a full rebuild round identically.
    private void TimingDeltas(int first, int end)
    {
        for (int i = first; i < end; i++)
        {
            uint f = flags[i];
            int sign = (f & Ccw) == 0 ? 1 : -1;
            bool mid = (f & Mid) != 0;
            double inv = (f & Three) == 0 ? 0 : 3.1415926 / 3.0;
            double u = mid ? 0 : inv * sign;
            bool previousMid = inv != 0 && angles[i - 1] == 999f;
            double adjust = previousMid ? u - (T + inv) * sign : u;
            double m = M(entryAngle[i] + adjust, exitAngle[i] + (mid ? adjust : 0), sign);
            double beat = 60.0 / bpm / speed[i];
            entryTime[i + 1] = m <= 1E-06 || m >= 6.283184482025146 ? mid ? 0 : 2 * beat : m / P * beat;
            if (previousMid)
            {
                u -= (Math.PI * 2 + inv) * sign;
                m = M(entryAngle[i] + u, exitAngle[i] + (mid ? u : 0), sign);
            }
            Length(i, m, (f & HasHold) == 0 ? 0 : holds[holdIndex[i]].Length);
            entryBeat[i] = angleLength[i] / Math.PI + ((f & HasExtra) == 0 ? 0 : extra[i].Beats);
        }
    }

    private void Timing(int start, float adjustedTicks, double crotchet, CancellationToken token)
    {
        if (Count == 1) return;
        if (start == 0)
        {
            entryBeat[0] = -1;
            entryTime[1] = crotchet * (adjustedTicks - 1f) +
                M(entryAngle[0], exitAngle[0], (flags[0] & Ccw) == 0 ? 1 : -1) / P * (60.0 / bpm / speed[0]);
            if (!double.IsFinite(entryTime[1]) || entryTime[1] < 0) throw new FormatException("Invalid first entry");
        }
        int first = Math.Max(1, start);
        if (Count - start < 65536) TimingDeltas(first, Count - 1);
        else Parallel.For(start / Block, (Count - 2) / Block + 1, new ParallelOptions { CancellationToken = token },
            block => TimingDeltas(Math.Max(first, block * Block), (int)Math.Min(Count - 1, (block + 1L) * Block)));
        double acc = start == 0 ? 0 : boundaries[start / Block].Beat;
        for (int i = Math.Max(1, start); i < Count - 1; i++)
        {
            if ((i & (Block - 1)) == 0)
            {
                token.ThrowIfCancellationRequested();
                if (boundaries != null)
                {
                    boundaries[i / Block].Beat = acc;
                    boundaries[i / Block].MaxBpm = HighestBPM;
                }
            }
            double t = entryTime[i] + entryTime[i + 1];
            uint f = flags[i];
            if ((f & (HasHold | HasExtra)) != 0)
            {
                double beat = 60.0 / bpm / speed[i];
                if ((f & HasHold) != 0) t += holds[holdIndex[i]].Length * 2 * beat;
                if ((f & HasExtra) != 0) t += extra[i].Beats * beat;
            }
            if (!double.IsFinite(t) || t < entryTime[i]) throw new FormatException("Non-monotone timing at " + i);
            entryTime[i + 1] = t;
            double delta = entryBeat[i];
            entryBeat[i] = acc;
            acc += delta;
            float rate = speed[i] * bpm;
            if (rate > HighestBPM) HighestBPM = rate;
        }
        if (boundaries != null && ((Count - 1) & (Block - 1)) == 0)
        {
            boundaries[(Count - 1) / Block].Beat = acc;
            boundaries[(Count - 1) / Block].MaxBpm = HighestBPM;
        }
    }

    internal void RewindAngle(float adjustedTicks)
    {
        entryAngle[0] = 4.71238898038469;
        angleLength[0] = (adjustedTicks - 1f) * Math.PI + M(entryAngle[0], exitAngle[0], (flags[0] & Ccw) == 0 ? 1 : -1);
        Revision++;
    }

    private ref readonly Appearance StyleAt(int id)
    {
        if (!applied) return ref initial;
        return ref runs[RunAt(id)];
    }

    private int RunAt(int id)
    {
        int block = id / Block, lo = runIndex[block];
        int hi = block + 1 < runIndex.Length ? runIndex[block + 1] + 1 : runs.Count;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (runs[mid].First > id) hi = mid;
            else lo = mid;
        }
        return lo;
    }

    internal void Read(int id, out FloorSample f)
    {
        if ((uint)id >= Count) throw new ArgumentOutOfRangeException(nameof(id));
        ref readonly var a = ref StyleAt(id);
        uint bits = flags[id];
        f = new FloorSample
        {
            Id = id, Prev = Math.Max(0, id - 1), Next = id + 1 == Count ? -1 : id + 1,
            NumPlanets = (bits & Three) == 0 ? 2 : 3, TapsNeeded = (bits & HasTaps) == 0 ? 1 : taps[id],
            HoldLength = -1, Region = -1, AngleCorrection = -1, Speed = speed[id], RadiusScale = a.Radius,
            MarginScale = a.Margin, LengthMult = a.Length, WidthMult = a.Width, EntryAngle = entryAngle[id],
            ExitAngle = exitAngle[id], AngleLength = angleLength[id], EntryTime = entryTime[id],
            EntryTimePitchAdj = entryTime[id] / songPitch, EntryBeat = entryBeat[id], Direction = id == 0 ? -999f : angles[id - 1],
            LegacyDirection = id > 0 && LegacyPath != null ? LegacyPath[id - 1] : 'S', RotateCamera = 0, StartRot = default, Unstable = false, Arguments = null,
            StartPos = new Vector3(x[id], y[id]), StartScale = new Vector3(a.Scale, a.Scale),
            OffsetPos = new Vector3(offsetX[id], offsetY[id]), PlanetEase = a.Ease, EaseParts = a.Parts, EaseBehavior = a.Behavior,
            CCW = (bits & Ccw) != 0, MidSpin = (bits & Mid) != 0, Swirl = (bits & Swirl) != 0,
            Turnaround = (bits & Turn) != 0, Auto = (bits & Auto) != 0, ShouldBeAutoPlayed = (bits & ShouldAuto) != 0,
            Safe = (bits & Safe) != 0, Landable = true, Stick = (bits & Stick) != 0, IsPortal = (bits & End) != 0,
            Destination = (bits & End) != 0 ? Portal.EndOfLevel : default, FreeRoam = (bits & Free) != 0,
            HideJudgment = (bits & HideJudgment) != 0, HideIcon = (bits & HideIcon) != 0,
            ShowStatus = (bits & (Auto | Status)) == (Auto | Status), ConditionalChange = (bits & Conditional) != 0,
            HasHitEffects = (bits & Hit) != 0, FreeOnBeat = HitSound.None, FreeOffBeat = HitSound.None,
            MoveCamAtEnd = true, EndEase = Ease.InOutSine
        };
        if ((bits & HasHold) != 0)
        {
            var h = holds[holdIndex[id]];
            f.HoldLength = h.Length; f.HoldDistance = h.Distance; f.ShowHoldTiming = h.Landing;
        }
        if ((bits & HasExtra) != 0)
        {
            var e = extra[id];
            f.ExtraBeats = e.Beats; f.AngleCorrection = e.Correction; f.CountdownTicks = e.Ticks;
        }
        if (f.HasHitEffects && checkpointIndex.TryGetValue(id, out int index))
        {
            f.Checkpoint = true; f.CheckpointOffset = checkpoints[index].Offset; f.ScrubFourBack = checkpoints[index].ScrubFourBack;
        }
        if (!f.FreeRoam) return;
        var r = regions[f.Region = regionIndex[id]];
        f.FreeDimensions = new Vector2(r.Width, r.Height); f.FreeOffset = r.Offset;
        f.EndEarlyBeats = r.OutTime; f.EndEase = r.OutEase; f.MoveCamAtEnd = r.MoveCam;
        f.FreeOnBeat = r.OnBeat; f.FreeOffBeat = r.OffBeat;
    }

    internal void ReadCell(int region, int cell, out FloorSample f)
    {
        var r = regions[region];
        if ((uint)cell >= r.Width * r.Height) throw new ArgumentOutOfRangeException(nameof(cell));
        Read(r.Id, out f);
        f.Prev = f.Id; f.Region = region; f.Direction = 0; f.LegacyDirection = 'R';
        f.EntryAngle = -1.5707963705062866; f.ExitAngle = 1.5707963705062866;
        f.Landable = r.Landable(cell);
        f.Warning = VirtualRegionRecord.Contains(r.Warning, cell);
        f.Swirl = VirtualRegionRecord.Contains(r.Swirl, cell);
        float step = tileSize * f.RadiusScale;
        float angle = 90f * ((float)P / 180f);
        var v = new Vector3((float)Math.Cos(angle), (float)Math.Sin(angle));
        var origin = new Vector3(r.Offset.x + r.Offset.y * v.x, r.Offset.y * v.y) * step;
        var delta = Vector3.right * (cell % r.Width) * step + v * (cell / r.Width) * step;
        f.StartPos = f.Landable ? f.StartPos + origin + delta : Vector3.one * 99999f;
    }

    internal int LowerBound(double time) => Bound(time, false);
    internal int UpperBound(double time) => Bound(time, true);
    private int Bound(double time, bool upper)
    {
        int lo = 0, hi = Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (upper ? entryTime[mid] <= time : entryTime[mid] < time) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private bool IsPlayerHit(int id) => id > 0 && (flags[id] & (Mid | ShouldAuto)) == 0;
    internal int HitRank(int endExclusive)
    {
        if ((uint)endExclusive > Count) throw new ArgumentOutOfRangeException(nameof(endExclusive));
        if (endExclusive == Count) return PlayerHitCount;
        int block = endExclusive / Block, n = rank[block];
        for (int i = block * Block; i < endExclusive; i++) if (IsPlayerHit(i)) n++;
        return n;
    }

    internal int HitSelect(int zeroBased)
    {
        if ((uint)zeroBased >= PlayerHitCount) throw new ArgumentOutOfRangeException(nameof(zeroBased));
        int lo = 0, hi = rank.Length;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (rank[mid] <= zeroBased) lo = mid; else hi = mid;
        }
        int skip = zeroBased - rank[lo];
        for (int i = lo * Block; i < Count; i++) if (IsPlayerHit(i) && skip-- == 0) return i;
        throw new InvalidOperationException("Invalid hit rank");
    }

    public void Dispose()
    {
        Count = 0;
        entryAngle = exitAngle = angleLength = entryBeat = entryTime = null;
        x = y = offsetX = offsetY = speed = angles = null;
        rawX = rawY = null; boundaries = null; leaves = null; presence = null;
        flags = null; twirl = null; rank = runIndex = null;
        ClearTables();
        sources.Clear(); rows.Clear(); positions.Clear(); earlier.Clear(); textureIds.Clear(); textures.Clear(); comments.Clear();
    }
}
