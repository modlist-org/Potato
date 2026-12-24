using System;
using System.Collections.Generic;
using System.Threading;
using ADOFAI;
using UnityEngine;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed partial class VirtualFloorStore
{
    private struct Boundary
    {
        internal Appearance Style;
        internal Vector2 Carry, Pending, Radius;
        internal uint State;
        internal float Incoming, MaxBpm, MaxEffect, MinX, MinY, MaxX, MaxY;
        internal int Hits, Planets, Runs, Paints, Animations, Holds, Sounds, HoldSounds, Regions, Checkpoints;
        internal double Beat;
        internal bool Speed, Revert;
    }

    private Boundary[] boundaries;
    private float[] rawX, rawY;
    private ulong[] presence;
    private Bounds[] leaves;
    private readonly SortedList<int, bool> comments = new();
    private struct Step
    {
        internal float X, Y;
        internal double Exit, Entry;
    }
    private Step[] steps;
    private bool editing;
    internal bool AnimateSpeed;
    internal int RecomputedFloors { get; private set; }

    private void SaveBoundary(int i, Appearance style, Vector2 carry, Vector2 pending, Vector2 radius,
        uint state, float incoming, bool speedChange, bool revert)
    {
        ref var b = ref boundaries[i / Block];
        b.Style = style; b.Carry = carry; b.Pending = pending; b.Radius = radius;
        b.State = state; b.Incoming = incoming; b.Speed = speedChange; b.Revert = revert;
        b.MaxEffect = HighestEffectBPM; b.Planets = MaxPlanets; b.Hits = PlayerHitCount;
        b.MinX = chartMinX; b.MinY = chartMinY; b.MaxX = chartMaxX; b.MaxY = chartMaxY;
        b.Runs = runs.Count; b.Paints = paints.Count; b.Animations = animations.Count;
        b.Holds = holds.Count; b.Sounds = sounds.Count; b.HoldSounds = holdSounds.Count;
        b.Regions = regions.Count; b.Checkpoints = checkpoints.Count;
    }

    private static void Trim<T>(List<T> list, int count) => list.RemoveRange(count, list.Count - count);

    private static void Trim<T>(SortedList<int, T> table, int first)
    {
        while (table.Count > 0 && table.Keys[table.Count - 1] >= first) table.RemoveAt(table.Count - 1);
    }

    private void RestoreBoundary(int start)
    {
        ref var b = ref boundaries[start / Block];
        HighestBPM = b.MaxBpm; HighestEffectBPM = b.MaxEffect; MaxPlanets = b.Planets; PlayerHitCount = b.Hits;
        chartMinX = b.MinX; chartMinY = b.MinY; chartMaxX = b.MaxX; chartMaxY = b.MaxY;
        Trim(runs, b.Runs); Trim(paints, b.Paints); Trim(animations, b.Animations);
        Trim(holds, b.Holds); Trim(sounds, b.Sounds); Trim(holdSounds, b.HoldSounds);
        Trim(regions, b.Regions); Trim(checkpoints, b.Checkpoints);
        Trim(holdIndex, start); Trim(taps, start); Trim(regionIndex, start);
        Trim(icons, start); Trim(checkpointIndex, start); Trim(extra, start);
        Revision++;
    }

    private int RowStart(int floor)
    {
        int lo = 0, hi = rows.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (rows[mid].Id < floor) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    internal void ResizeEditor(int count)
    {
        int blocks = checked((count - 1) / Block + 1);
        if (angles.Length != count - 1) Array.Resize(ref angles, count - 1);
        if (x.Length < count)
        {
            int capacity = checked(blocks * Block);
            Array.Resize(ref x, capacity); Array.Resize(ref y, capacity);
            Array.Resize(ref offsetX, capacity); Array.Resize(ref offsetY, capacity);
            Array.Resize(ref speed, capacity); Array.Resize(ref flags, capacity);
            Array.Resize(ref entryAngle, capacity); Array.Resize(ref exitAngle, capacity);
            Array.Resize(ref angleLength, capacity); Array.Resize(ref entryBeat, capacity);
            Array.Resize(ref entryTime, capacity); Array.Resize(ref twirl, capacity / 64);
        }
        Count = count;
        Array.Resize(ref rawX, x.Length); Array.Resize(ref rawY, x.Length);
        Array.Resize(ref rank, blocks); Array.Resize(ref runIndex, blocks);
        Array.Resize(ref boundaries, blocks); Array.Resize(ref leaves, (count - 1) / 256 + 1);
        Array.Resize(ref presence, twirl.Length);
    }

    internal void BeginRows(int start, bool play)
    {
        editing = !play;
        int first = RowStart(start), source = sources.Count, position = positions.Count;
        for (int k = rows.Count - 1; k >= first; k--)
        {
            if (rows[k].Type == E.PositionTrack) position--;
            else if (rows[k].Type != E.Twirl) source--;
        }
        Trim(rows, first); Trim(sources, source); Trim(positions, position);
        Trim(comments, start);
        Array.Clear(twirl, start >> 6, twirl.Length - (start >> 6));
        Array.Clear(presence, start >> 6, presence.Length - (start >> 6));
        ClearEvents();
    }

    internal void EditorBits(int first, ulong bits)
    {
        int at = first >> 6;
        presence[at] |= bits << first;
        twirl[at] |= bits << first;
        int shift = first & 63;
        if (shift == 0 || at + 1 >= presence.Length) return;
        presence[at + 1] |= bits >> (64 - shift);
        twirl[at + 1] |= bits >> (64 - shift);
    }

    internal void EditorAction(int floor, LevelEvent value)
    {
        if (value == null || value.eventType == E.Twirl)
        {
            if (value != null && !value.active) return;
            presence[floor >> 6] |= 1UL << floor;
            twirl[floor >> 6] ^= 1UL << floor;
            rows.Add(new Row { Id = floor, Type = E.Twirl, Ordinal = rows.Count });
            return;
        }
        if (floor != value.floor)
        {
            value = value.Copy();
            value.floor = floor;
        }
        if (value.eventType == E.EditorComment && value.active) comments[floor] = true;
        Add(value, rows.Count);
    }

    internal void CompileEditor(int start, EditorClock clock, CancellationToken token)
    {
        if (!(clock.TileSize > 0 && clock.Bpm > 0 && clock.SongPitch > 0 && clock.EffectPitch > 0) ||
            !float.IsFinite(clock.TileSize) || !float.IsFinite(clock.Bpm) || !float.IsFinite(clock.SongPitch) ||
            !float.IsFinite(clock.EffectPitch)) throw new ArgumentException("Invalid editor clock");
        SetSteps(clock.TileSize);
        RecomputedFloors = Count - start;
        if (start == 0) ClearTables(); else RestoreBoundary(start);
        PathFrom(start, token);
        SetGameWorld(clock.GameWorld);
        ApplyFrom(start, clock.Bpm, clock.SongPitch, clock.EffectPitch, clock.AdjustedTicks, clock.Crotchet, token);
        token.ThrowIfCancellationRequested();
    }

    internal void CompilePlay() => CompileEvents();

    internal void RefreshIcons(int first, int end)
    {
        RecomputedFloors = 0;
        for (int i = first; i < end; i++)
        {
            int k = RowStart(i);
            SetIcon(i, k, RowStart(i + 1), PreviousSpeed(i, k));
        }
        Revision++;
    }

    private bool PreviousSpeed(int i, int k)
    {
        while (--k >= 0 && rows[k].Id == i - 1)
            if (rows[k].Type == E.SetSpeed && sources[rows[k].Index].active) return true;
        return false;
    }

    internal void EditorBounds(int first, int end, out Bounds box)
    {
        if (first < 0 || first >= end || end > Count) throw new ArgumentOutOfRangeException(nameof(first));
        box = leaves[first >> 8];
        for (int i = (first >> 8) + 1; i <= (end - 1) >> 8; i++) box.Encapsulate(leaves[i]);
    }

    internal void ReadEditor(int id, E filter, out EditorVisual visual)
    {
        Read(id, out var floor);
        var a = StyleAt(id);
        var p = paints[a.Paint];
        var color = Pixel(p, id, -1, 0, volume);
        var bits = flags[id];
        var icon = (FloorIcon)((bits >> 16) & 31);
        E eventIcon = EventIcon(id);
        if (filter != E.None)
        {
            int first = RowStart(id), end = first;
            while (end < rows.Count && rows[end].Id == id) end++;
            icon = ChooseIcon(id, first, end, PreviousSpeed(id, first), filter, out eventIcon, out _);
        }
        if ((bits & (End | Custom)) == End) icon = FloorIcon.Portal;
        if (AnimateSpeed)
            icon = icon switch
            {
                FloorIcon.Rabbit => FloorIcon.AnimatedRabbit,
                FloorIcon.DoubleRabbit => FloorIcon.AnimatedDoubleRabbit,
                FloorIcon.Snail => FloorIcon.AnimatedSnail,
                FloorIcon.DoubleSnail => FloorIcon.AnimatedDoubleSnail,
                _ => icon
            };
        bool swirl = icon == FloorIcon.Swirl;
        float arc = swirl ? (float)M((float)entryAngle[id], (float)exitAngle[id], floor.CCW ? -1 : 1) : 0;
        float alpha = Math.Max(.1f, a.Opacity);
        var pose = new TilePose
        {
            Position = floor.StartPos, Euler = new Vector3(0, 0, a.Rotation), Scale = new Vector3(a.Scale, a.Scale, 1),
            Color = color, TopGlow = color, BottomGlow = color, Shadow = p.Shadow, IconColor = Color.white,
            Opacity = alpha, HoldOpacity = alpha, Order = (100 + Count - id) * 5, Glow = p.Glow,
            TextureId = p.Texture, TextureScale = p.TextureScale, Style = p.Style, Outline = p.Outline,
            Body = true, Top = true, Bottom = true, Icon = icon, IconScale = 1, CustomIcon = (bits & Custom) != 0,
            FlipIcon = swirl && floor.CCW, RedSwirl = swirl && (arc > 1e-6f || floor.MidSpin) && arc < 3.1415918f,
            IconId = -1, SpriteId = -1, OutlineId = -1, DontChangeSprite = true
        };
        floor.StartPos = new Vector3(rawX[id], rawY[id]);
        floor.StartRot = pose.Euler;
        visual = new EditorVisual { Floor = floor, Pose = pose, EventIcon = eventIcon, Comment = comments.ContainsKey(id) };
    }
}
