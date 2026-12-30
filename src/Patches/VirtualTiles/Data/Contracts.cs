using System;
using System.Collections.Generic;
using System.Text;
using ADOFAI;
using DG.Tweening;
using UnityEngine;
using static ADOFAI.LevelEventType;

namespace Potato;

public enum VirtualTileMode { Off = 0, On = 1 }

// A list whose items are read in place. List<T> copies a large struct on every index.
internal sealed class RefList<T> where T : struct
{
    private T[] items = Array.Empty<T>();
    internal int Count { get; private set; }
    internal T[] Raw => items;
    internal ref T this[int index] => ref items[index];

    internal int Capacity
    {
        get => items.Length;
        set => Array.Resize(ref items, Math.Max(value, Count));
    }

    internal void Add(in T item)
    {
        // The item may live in the array that grows.
        T copy = item;
        if (Count == items.Length) Capacity = Math.Max(4, Count * 2);
        items[Count++] = copy;
    }

    internal void Trim(int count) => Count = Math.Min(Count, count);
    internal void Clear() => Count = 0;
    public Span<T>.Enumerator GetEnumerator() => items.AsSpan(0, Count).GetEnumerator();
}

internal struct FloorSample
{
    public int Id, Prev, Next, NumPlanets, TapsNeeded, HoldLength, CountdownTicks;
    public int EaseParts, Region, EndEarlyBeats, CheckpointOffset;
    public double EntryTime, EntryTimePitchAdj, EntryBeat, EntryAngle, ExitAngle;
    public double AngleLength, MarginScale;
    public float Speed, RadiusScale, ExtraBeats, RotateCamera, AngleCorrection;
    public float LengthMult, WidthMult, HoldDistance, Direction;
    public char LegacyDirection;
    public Vector3 StartPos, StartRot, StartScale, OffsetPos;
    public Vector2 FreeOffset, FreeDimensions;
    public Ease PlanetEase, EndEase;
    public EasePartBehavior EaseBehavior;
    public HitSound FreeOnBeat, FreeOffBeat;
    public Portal Destination;
    public string Arguments;
    public bool CCW, MidSpin, Swirl, Turnaround, Auto, ShouldBeAutoPlayed;
    public bool Safe, Landable, Unstable, Stick, IsPortal, FreeRoam, MoveCamAtEnd;
    public bool HideJudgment, HideIcon, Warning, ShowStatus, ShowHoldTiming;
    public bool ConditionalChange, Checkpoint, ScrubFourBack, HasHitEffects;
}

internal struct TilePose
{
    public Vector3 Position, Euler, Scale;
    public float Opacity, Glow, Extend, TextureScale, IconAngle, IconScale;
    public float Flash, FlashColor;
    public Color Color, Shadow, IconColor, TopGlow, BottomGlow;
    public Vector4 UV2Offset;
    public TrackStyle Style;
    public FloorIcon Icon;
    public int TextureId, SpriteId, IconId, OutlineId, Order, SortingLayerId, Layer;
    public bool Body, Top, Bottom, Outline, FlipIcon, CustomIcon, RedSwirl, GraySpeed;
    public bool DontChangeSprite, DisableGlow;
}

internal enum VirtualPhase : byte
{
    Prepare, Timed, Scrub, Hit, Perfect, EarlyPerfect, LatePerfect, VeryEarly,
    VeryLate, TooEarly, TooLate, Loss, Checkpoint, Input, Hitbox, Audio
}

internal struct VirtualEvent
{
    public long Key;
    public int FloorId, SourceId, Repeat;
    public LevelEventType Type;
    public double StartTime, StartEffectOffset;
    public float DegreeOffset, Duration;
    public ushort ConditionalMask;
    public bool RunOnHit, Manual, Hifi, DisableIfMin, DisableIfMax;
    public bool BackgroundImage;
}

internal interface IVirtualSink
{
    bool Allows(in VirtualEvent item, VirtualPhase phase);
    void Emit(in VirtualEvent item, VirtualPhase phase);
}

internal enum VirtualEventRoute : byte { Data, Range, Settings, Host, Pinned, Decoration, Trigger }

internal static class EventRouteTable
{
    private static readonly bool[] known = BuildKnown();

    private static bool[] BuildKnown()
    {
        var values = (LevelEventType[])Enum.GetValues(typeof(LevelEventType));
        int max = 0;
        for (int i = 0; i < values.Length; i++)
            if ((int)values[i] > max) max = (int)values[i];
        var table = new bool[max + 1];
        for (int i = 0; i < values.Length; i++)
            if ((int)values[i] >= 0) table[(int)values[i]] = true;
        return table;
    }

    internal static bool IsKnown(LevelEventType type) =>
        (uint)type < (uint)known.Length ? known[(int)type] : Enum.IsDefined(typeof(LevelEventType), type);

    internal static VirtualEventRoute Route(LevelEventType type) => type switch
    {
        None or LevelSettings or SongSettings or TrackSettings or BackgroundSettings or CameraSettings
            or MiscSettings or EventSettings or DecorationSettings => VirtualEventRoute.Settings,
        Twirl or SetSpeed or PositionTrack or Pause or Hold or MultiPlanet or AutoPlayTiles or Hide
            or ScaleMargin or ScaleRadius or Multitap or TileDimensions or SetFloorIcon or ColorTrack
            or ChangeTrack or AnimateTrack or SetPlanetRotation or SetHitsound or SetHoldSound or FreeRoam
            or FreeRoamTwirl or FreeRoamRemove or FreeRoamWarning or EditorComment or Bookmark => VirtualEventRoute.Data,
        MoveTrack or RecolorTrack => VirtualEventRoute.Range,
        AddDecoration or AddObject or AddParticle or AddText => VirtualEventRoute.Decoration,
        RepeatEvents or SetConditionalEvents => VirtualEventRoute.Trigger,
        Checkpoint or MoveCamera or SetFilterAdvanced or AddComponent or SetObject or SetInputEvent => VirtualEventRoute.Pinned,
        Flash or ShakeScreen or SetFilter or Bloom or HallOfMirrors or LevelEventType.ScreenTile or LevelEventType.ScreenScroll
            or CustomBackground or SetFrameRate or MoveDecorations or SetText or SetDefaultText or SetParticle
            or EmitParticle or PlaySound or KillPlayer or ScalePlanets or CallMethod => VirtualEventRoute.Host,
        // Registered extensions need the real patched ApplyEvent and a stable source floor.
        _ => VirtualEventRoute.Pinned
    };
}

internal struct VirtualSoundRecord
{
    public int Id;
    public GameSound GameSound;
    public HitSound HitSound;
    public float Volume;
}

internal struct VirtualHoldSoundRecord
{
    public int Id;
    public HoldStartSound Start;
    public HoldLoopSound Loop;
    public HoldEndSound End;
    public HoldMidSound Mid;
    public HoldMidSoundType MidType;
    public HoldMidSoundTimingRelativeTo Timing;
    public float Delay, Volume;
}

internal struct VirtualHoldRecord
{
    public int Id, Length;
    public float Distance;
    public bool Landing;
}

internal struct VirtualCheckpointRecord
{
    public int Offset;
    public bool ScrubFourBack;
}

internal struct VirtualRegionRecord
{
    public int Id, Width, Height, Duration, OutTime;
    public Ease OutEase;
    public bool MoveCam;
    public HitSound OnBeat, OffBeat;
    public Vector2 Offset;
    internal ulong[] Removed, Warning, Swirl;
    internal static bool Contains(ulong[] bits, int i) => bits != null && (bits[i >> 6] & (1UL << i)) != 0;
    internal bool Landable(int cell) => (uint)cell < (uint)(Width * Height) && !Contains(Removed, cell);
}

internal struct VirtualRangeDescriptor
{
    public int Lo, Hi, Stride, Mask;
    public long Key;
    public LevelEventType Type;
    public Vector2 Offset, Scale;
    public float Rotation, Opacity;
}

internal struct VirtualBoundsSummary
{
    public Bounds Swept;
    public double Earliest, Latest;
}

internal struct ActionRef
{
    internal long Offset;
    internal int Length, Floor, Ordinal, TypeId;
}

internal sealed class ChartDraft : IDisposable
{
    internal bool UseStock;
    internal int LogicalFloorCount, Version, TwirlCount;
    internal LoadResult Status = LoadResult.Error;
    internal string Reason;
    internal Dictionary<string, object> Settings;
    internal byte[] SettingsSource;
    internal Dictionary<string, byte[]> Extensions;
    internal float[] Angles;
    internal string LegacyPath;
    internal ulong[] TwirlBits, Presence;
    internal readonly Dictionary<int, int> Mixed = new();
    internal readonly List<ActionRef> Actions = new(), Decorations = new();
    private readonly List<byte[]> slabs = new();
    private const int Page = 1 << 20;
    private long length, budget;
    // The file of a cached chart. It takes the place of the slabs.
    internal byte[] Packed;

    internal void Toggle(int floor)
    {
        if ((uint)floor >= (uint)LogicalFloorCount) return;
        TwirlBits[floor >> 6] ^= 1UL << floor;
        Presence[floor >> 6] |= 1UL << floor;
    }

    internal void Append(List<ActionRef> rows, ActionRef row, byte[] data, int start = 0)
    {
        row.Offset = length;
        Spend(row.Length);
        for (int i = 0; i < row.Length;)
        {
            int offset = (int)(length % Page);
            if (offset == 0) slabs.Add(new byte[Page]);
            int n = Math.Min(Page - offset, row.Length - i);
            Buffer.BlockCopy(data, start + i, slabs[slabs.Count - 1], offset, n);
            length += n;
            i += n;
        }
        rows.Add(row);
    }

    private void Spend(long bytes)
    {
        if ((budget += bytes) > 256L * Page) throw new FormatException("Packed action budget exceeded");
    }

    // Takes over the slabs of a worker's part. The result is what the offsets of its rows grow by.
    internal long Adopt(ChartDraft part)
    {
        long start = (long)slabs.Count * Page;
        Spend(part.budget);
        slabs.AddRange(part.slabs);
        length = (long)slabs.Count * Page;
        return start;
    }

    internal Dictionary<string, object> Decode(ActionRef row)
    {
        var bytes = Record(row, out int offset);
        string json = Encoding.UTF8.GetString(bytes, offset, row.Length);
        return (Dictionary<string, object>)Parse(Version == 7 ? MigrateV7(json) : json);
    }

    // LevelData.LoadLevel rewrites only these two spellings before decoding again.
    internal static string MigrateV7(string json) =>
        json.Replace("\"enabled\": true", "\"active\": true").Replace("\"enabled\": false", "\"active\": false");

    internal static object Parse(string json) => FastJsonParser.Parse(json, false);

    internal byte[] Source(ActionRef row)
    {
        var bytes = Record(row, out int offset);
        if (bytes.Length == row.Length) return bytes;
        var copy = new byte[row.Length];
        Buffer.BlockCopy(bytes, offset, copy, 0, copy.Length);
        return copy;
    }

    // The slab that holds the row, or a copy of a row that spans two.
    internal byte[] Record(ActionRef row, out int offset)
    {
        if (Packed != null)
        {
            offset = (int)row.Offset;
            return Packed;
        }
        int index = (int)(row.Offset / Page);
        offset = (int)(row.Offset % Page);
        var bytes = slabs[index];
        if (offset + row.Length > Page)
        {
            bytes = new byte[row.Length];
            for (int i = 0; i < row.Length; offset = 0)
            {
                int n = Math.Min(Page - offset, row.Length - i);
                Buffer.BlockCopy(slabs[index++], offset, bytes, i, n);
                i += n;
            }
        }
        return bytes;
    }

    public void Dispose()
    {
        slabs.Clear();
        Packed = null;
        Actions.Clear();
        Decorations.Clear();
        Mixed.Clear();
        Settings = null;
        SettingsSource = null;
        Extensions = null;
        Angles = null;
        TwirlBits = Presence = null;
    }
}
