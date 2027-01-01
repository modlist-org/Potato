using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using ADOFAI;
using DG.Tweening;
using DG.Tweening.Core.Easing;
using UnityEngine;

namespace Potato;

// Times are on the store's tween clock, in seconds.
internal struct VirtualTween
{
    internal Vector4 From, To;
    internal double Start;
    internal float Duration;
    internal Ease Ease;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Eval(Ease ease, float elapsed, float duration) =>
        ease == Ease.Linear ? elapsed / duration :
        EaseManager.Evaluate(ease, null, elapsed, duration, ease is >= Ease.Flash and <= Ease.InOutFlash ? 1f : 1.70158f, 0f);

    internal Vector4 Sample(double song, out bool complete)
    {
        float elapsed = (float)(song - Start);
        complete = elapsed >= Duration || Duration <= 0;
        if (complete) return To;
        if (elapsed <= 0) return From;
        return From + (To - From) * Eval(Ease, elapsed, Duration);
    }
}

internal sealed class VirtualDecorationScheduler
{
    private enum Property { X, Y, OffsetX, OffsetY, PivotX, PivotY, Rotation, ScaleX, ScaleY, Color, Opacity, Parallax, Count }
    private const int Width = (int)Property.Count;
    private struct Move
    {
        internal int Single, End, Mask;
        internal int[] Targets;
        internal Ease Ease;
        internal DecPlacementType Placement;
        internal bool Place, ColorUsed, ParallaxUsed;
        internal Vector2 Position, Offset, Pivot, Scale, Parallax;
        internal float Rotation, Opacity;
        internal Color Color;
        internal bool? Visible;
        internal int? Depth;
        internal ImageChange Image;

        internal void Compile()
        {
            if (!float.IsNaN(Position.x) || !float.IsNaN(Position.y)) Mask |= 3;
            if (!float.IsNaN(Offset.x) || !float.IsNaN(Offset.y)) Mask |= 3 << (int)Property.OffsetX;
            if (!float.IsNaN(Pivot.x) || !float.IsNaN(Pivot.y)) Mask |= 3 << (int)Property.PivotX;
            if (!float.IsNaN(Scale.x) || !float.IsNaN(Scale.y)) Mask |= 3 << (int)Property.ScaleX;
            if (!float.IsNaN(Rotation)) Mask |= 1 << (int)Property.Rotation;
            if (!float.IsNaN(Opacity)) Mask |= OpacityBit;
            if (ColorUsed) Mask |= 1 << (int)Property.Color;
            if (ParallaxUsed) Mask |= 1 << (int)Property.Parallax;
            if (Place || Visible.HasValue || Depth.HasValue || Image != null) Mask |= Touched;
        }
    }

    private sealed class ImageChange
    {
        internal string File;
        internal TextureManager.CustomSprite Sprite;
        internal int Generation;
        internal bool? Smooth, MaskDepth;
        internal Vector2? Size, Crop;
        internal MaskingType? Mask;
        internal int? Front, Back;

        internal bool Plain => !Smooth.HasValue && !MaskDepth.HasValue && !Size.HasValue && !Crop.HasValue && !Mask.HasValue &&
            !Front.HasValue && !Back.HasValue;

        internal void Apply(scrDecoration d)
        {
            if (File != null)
            {
                var sprite = Sprite;
                if (Generation != LevelLifecycle.DecorationGeneration || sprite == null || !sprite.sprite)
                {
                    var sprites = scrDecorationManager.instance.imageHolder.customSprites;
                    sprite = d is scrParticleDecoration && File.Length != 0 ? sprites[File] : sprites.GetValueOrDefault(File, null);
                    Sprite = sprite;
                    Generation = LevelLifecycle.DecorationGeneration;
                }
                if (d is scrParticleDecoration particle) particle.SetSprite(File.Length == 0 ? null : sprite);
                if (d is scrVisualDecoration visual) visual.SetSprite(sprite);
            }
            if (d is not scrVisualDecoration image) return;
            if (Size.HasValue) image.SetTextureScaleMultiplier(Size.Value);
            if (Crop.HasValue)
            {
                image.croppedPivotOffset = Crop.Value / 100f;
                image.SetPosition(image.pivotPosVec, image.pivotOffsetVec);
            }
            if (Smooth.HasValue)
            {
                image.smoothing = Smooth.Value;
                image.SetSprite(null, sameSprite: true);
            }
            if (Mask.HasValue) image.SetMaskingType(Mask.Value);
            if (MaskDepth.HasValue) image.SetMaskingDepth(MaskDepth.Value);
            if (Front.HasValue || Back.HasValue) image.SetMaskingDepth(Front, Back);
        }
    }

    // EventProgram owns the sorted indices. Repeats share a source payload.
    private readonly DecoStore logical;
    private readonly int[] touched;
    private int touchedCount;
    private readonly Move[] moves;
    private readonly scrDecoration[] targets;
    private readonly VirtualTween[] lanes;
    // The usual move of position, rotation and often scale on a single clock, with any colour fade next to it.
    // Separate lanes lie 48 bytes apart and miss the cache in a busy frame. Set drops the joint; the next tick rebuilds it.
    private struct Joint
    {
        internal double Start;
        internal float Duration;
        internal Ease Ease;
        internal float X, Y, Rotation, ScaleX, ScaleY, ToX, ToY, ToRotation, ToScaleX, ToScaleY;
        internal int Mask;
        internal VirtualTween Tint;
    }
    private readonly Joint[] joints;
    private const int Turn = 3 | 1 << (int)Property.Rotation, Resize = 3 << (int)Property.ScaleX;
    private readonly int[] live;
    private readonly int[] pending;
    private readonly int[] changed;
    // What each live target changed in this tick, in the order of live.
    private DecoDirty[] results;
    // Next to the change: a native target, one that stays live, and one whose visibility cannot change.
    // They spare the main thread a read of the target's scattered state.
    private const DecoDirty OnMain = (DecoDirty)256, Unfinished = (DecoDirty)512, Plain = (DecoDirty)1024;
    private Action<int, int> evaluate;
    private double time;
    private readonly Vector4[] initial;
    private readonly int?[] depths;
    private readonly string[] files;
    private const int Depth = 1 << Width, File = Depth << 1, Visibility = File << 1, Placement = Visibility << 1;
    private const int Touched = Placement << 1;
    private const int OpacityBit = 1 << (int)Property.Opacity;
    private const int ColorBit = 1 << (int)Property.Color;
    private const int PositionColor = 3 | ColorBit;
    private bool fullReset, seeking;
    private int count;
    private int generation = -1;

    private static readonly EventField RelativeTo = new("relativeTo"), VisibleField = new("visible"), ImageName = new("decorationImage"),
        OriginalSize = new("originalSize"), CropOffset = new("cropPivotOffset"), DepthField = new("depth"),
        ParallaxField = new("parallax"), ParallaxOffset = new("parallaxOffset"), PositionOffset = new("positionOffset"),
        PivotOffset = new("pivotOffset"), RotationOffset = new("rotationOffset"), ScaleField = new("scale"), ColorField = new("color"),
        OpacityField = new("opacity"), Smoothing = new("imageSmoothing"), Masking = new("maskingType"), MaskingDepth = new("useMaskingDepth"),
        FrontDepth = new("maskingFrontDepth"), BackDepth = new("maskingBackDepth"), TagField = new("tag"), EaseField = new("ease");

    // What ffxMoveDecorationsPlus.Decode and Copy below give. False leaves an unusual event to them.
    private static bool Read(LevelEvent e, float tileSize, ref Move move)
    {
        var unused = new Vector2(float.NaN, float.NaN);
        if (!RelativeTo.TryGet(e, out move.Placement) || !EaseField.TryGet(e, out move.Ease) || !TagField.TryGet(e, out string _) ||
            !OriginalSize.TryGet(e, out Vector2 size) || !CropOffset.TryGet(e, out Vector2 crop) ||
            !ParallaxField.TryGet(e, out move.Parallax) || !ParallaxOffset.TryGet(e, out move.Offset) ||
            !PositionOffset.TryGet(e, out move.Position) || !PivotOffset.TryGet(e, out move.Pivot) ||
            !ScaleField.TryGet(e, out move.Scale) || !ColorField.TryGet(e, out string color) || !Masking.TryGet(e, out MaskingType mask) ||
            !RelativeTo.TrySwitch(e, out bool place) || !VisibleField.TrySwitch(e, out bool visible) ||
            !ImageName.TrySwitch(e, out bool image) || !OriginalSize.TrySwitch(e, out bool resize) ||
            !CropOffset.TrySwitch(e, out bool recrop) || !DepthField.TrySwitch(e, out bool depth) ||
            !ParallaxField.TrySwitch(e, out bool parallax) || !ParallaxOffset.TrySwitch(e, out bool offset) ||
            !PositionOffset.TrySwitch(e, out bool position) || !PivotOffset.TrySwitch(e, out bool pivot) ||
            !RotationOffset.TrySwitch(e, out bool rotation) || !ScaleField.TrySwitch(e, out bool scale) ||
            !ColorField.TrySwitch(e, out bool tint) || !OpacityField.TrySwitch(e, out bool opacity) ||
            !Smoothing.TrySwitch(e, out bool smooth) || !Masking.TrySwitch(e, out bool masks) ||
            !MaskingDepth.TrySwitch(e, out bool useDepth) || !FrontDepth.TrySwitch(e, out bool front) ||
            !BackDepth.TrySwitch(e, out bool back)) return false;
        move.Place = !place && move.Placement != DecPlacementType.LastPosition;
        move.Position = position ? unused : tileSize * move.Position;
        move.Offset = offset ? unused : tileSize * move.Offset;
        move.Pivot = pivot ? unused : tileSize * move.Pivot;
        move.Scale = scale ? unused : move.Scale / 100f;
        move.Rotation = rotation ? float.NaN : RotationOffset.Get<float>(e);
        move.Opacity = opacity ? float.NaN : OpacityField.Get<float>(e) / 100f;
        move.ColorUsed = !tint;
        // Nothing reads the color of a move that leaves it alone.
        if (!tint) move.Color = color.HexToColor();
        move.ParallaxUsed = !parallax;
        move.Parallax /= 100f;
        if (!visible) move.Visible = VisibleField.Get<bool>(e);
        if (!depth) move.Depth = DepthField.Get<int>(e);
        if (!image || !resize || !recrop || !smooth || !masks || !useDepth || !front || !back)
            move.Image = new ImageChange
            {
                File = image ? null : ImageName.Get<string>(e) ?? "",
                Size = resize ? null : size, Crop = recrop ? null : crop,
                Smooth = smooth ? null : Smoothing.Get<bool>(e), Mask = masks ? null : mask,
                MaskDepth = useDepth ? null : MaskingDepth.Get<bool>(e),
                Front = front ? null : FrontDepth.Get<int>(e), Back = back ? null : BackDepth.Get<int>(e)
            };
        return true;
    }

    internal VirtualDecorationScheduler(VirtualFloorStore store, int[] index, GameObject root, int capacity)
    {
        logical = DecoStore.Current;
        var decoder = root.AddComponent<ffxMoveDecorationsPlus>();
        var groups = new Dictionary<string, (int[] Ids, int First, int End)>(StringComparer.Ordinal);
        var ids = new Dictionary<scrDecoration, int>();
        var list = new List<scrDecoration>();
        // Moves that only set the same image share one object.
        var images = new Dictionary<string, ImageChange>(StringComparer.Ordinal);
        int Id(scrDecoration d)
        {
            if (ids.TryGetValue(d, out int n)) return n;
            ids.Add(d, n = list.Count);
            list.Add(d);
            return n;
        }
        moves = new Move[capacity];
        int next = 0, previous = -1;
        var read = new bool[capacity];
        // The tag of each move that Read took, found by the same workers.
        var names = new string[capacity];
        if (EventData.Works && RenderGuard.Exclusive(HarmonyLib.AccessTools.DeclaredMethod(typeof(ffxMoveDecorationsPlus), "Decode")))
        {
            var rows = new List<LevelEvent>(capacity);
            foreach (var item in store.Commands)
                if (item.Type == LevelEventType.MoveDecorations && previous != item.SourceId)
                    rows.Add(store.Materialize(previous = item.SourceId));
            previous = -1;
            float tileSize = ADOBase.controller.tileSize;
            System.Threading.Tasks.Parallel.For(0, (rows.Count + 1023) / 1024, part =>
            {
                for (int i = part * 1024, end = Math.Min(rows.Count, i + 1024); i < end; i++)
                    if (read[i] = Read(rows[i], tileSize, ref moves[i])) names[i] = TagField.Get<string>(rows[i]);
            });
        }
        decoder.decManager = scnGame.suitableDecManager;
        var unused = new Vector2(float.NaN, float.NaN);
        foreach (var item in store.Commands)
        {
            if (item.Type != LevelEventType.MoveDecorations) continue;
            if (previous == item.SourceId) { index[item.Key] = next - 1; continue; }
            previous = item.SourceId;
            bool ready = read[next];
            var e = ready && logical != null ? null : store.Materialize(previous);
            string tag = ready ? names[next] : e["tag"].ToString();
            if (!ready || logical == null && !groups.ContainsKey(tag))
            {
                decoder.targetTags.Clear();
                decoder.Decode(e);
            }
            if (!groups.TryGetValue(tag, out var group))
            {
                var rows = logical?.Resolve(tag) ?? decoder.decManager.GetTaggedDecorations(decoder.targetTags).Select(Id).ToArray();
                int first = rows.Length == 0 ? 0 : rows[0];
                int n = 0;
                while (n < rows.Length && rows[n] == first + n) n++;
                group = (n == rows.Length ? null : rows, first, first + rows.Length);
                groups.Add(tag, group);
            }
            index[item.Key] = next;
            ref Move move = ref moves[next++];
            move.Single = group.First;
            move.End = group.End;
            move.Targets = group.Ids;
            if (!ready) Copy(ref move);
            if (move.Image?.File != null && move.Image.Plain && !images.TryAdd(move.Image.File, move.Image)) move.Image = images[move.Image.File];
            else if (move.Image?.File != null)
            {
                move.Image.Generation = LevelLifecycle.DecorationGeneration;
                decoder.decManager.imageHolder.customSprites.TryGetValue(move.Image.File, out move.Image.Sprite);
            }
            move.Compile();
        }
        void Copy(ref Move move)
        {
            move.Ease = decoder.ease;
            move.Placement = decoder.movementType;
            move.Place = decoder.movementTypeUsed && move.Placement != DecPlacementType.LastPosition;
            move.Position = decoder.positionUsed ? decoder.targetPos : unused;
            move.Offset = decoder.parallaxOffsetUsed ? decoder.targetParallaxOffset : unused;
            move.Pivot = decoder.pivotUsed ? decoder.targetPivot : unused;
            move.Scale = decoder.scaleUsed ? decoder.targetScaleV2 : unused;
            move.Rotation = decoder.rotationUsed ? decoder.targetRot : float.NaN;
            move.Opacity = decoder.opacityUsed ? decoder.targetOpacity : float.NaN;
            move.ColorUsed = decoder.colorUsed;
            move.Color = decoder.targetColor;
            move.ParallaxUsed = decoder.parallaxUsed;
            move.Parallax = decoder.targetParallax / 100f;
            if (decoder.visibleUsed) move.Visible = decoder.visible;
            if (decoder.depthUsed) move.Depth = decoder.targetDepth;
            if (decoder.imageFilenameUsed || decoder.originalSizeUsed || decoder.cropPivotOffsetUsed ||
                decoder.smoothingUsed || decoder.maskingTypeUsed || decoder.useMaskingDepthUsed ||
                decoder.maskingFrontDepthUsed || decoder.maskingBackDepthUsed)
                move.Image = new ImageChange
                {
                    File = decoder.imageFilenameUsed ? decoder.targetImageFilename ?? "" : null,
                    Size = decoder.originalSizeUsed ? decoder.targetOriginalSize : null,
                    Crop = decoder.cropPivotOffsetUsed ? decoder.targetCropPivotOffset : null,
                    Smooth = decoder.smoothingUsed ? decoder.targetSmoothing : null,
                    Mask = decoder.maskingTypeUsed ? decoder.targetMaskingType : null,
                    MaskDepth = decoder.useMaskingDepthUsed ? decoder.targetUseMaskingDepth : null,
                    Front = decoder.maskingFrontDepthUsed ? decoder.targetMaskingFrontDepth : null,
                    Back = decoder.maskingBackDepthUsed ? decoder.targetMaskingBackDepth : null
                };
            else move.Image = null;
        }
        UnityEngine.Object.Destroy(decoder);
        targets = logical == null ? list.ToArray() : new scrDecoration[logical.Count];
        if (logical != null)
            for (int i = 0; i < targets.Length; i++) targets[i] = logical.At(i).Native;
        touched = new int[targets.Length];
        lanes = new VirtualTween[checked(targets.Length * Width)];
        joints = new Joint[logical == null ? 0 : targets.Length];
        live = new int[targets.Length];
        pending = new int[targets.Length];
        changed = new int[targets.Length];
        initial = new Vector4[lanes.Length];
        depths = new int?[targets.Length];
        files = new string[targets.Length];
    }

    internal void Start(int index, double start, float duration)
    {
        ref readonly var m = ref moves[index];
        generation = LevelLifecycle.DecorationGeneration;
        if (m.Mask == PositionColor && duration == 0 && logical != null &&
            m.Placement != DecPlacementType.LastPosition && float.IsFinite(m.Position.x) && float.IsFinite(m.Position.y))
        {
            for (int i = m.Targets == null ? m.Single : 0, end = m.Targets?.Length ?? m.End; i < end; i++)
            {
                int id = m.Targets == null ? i : m.Targets[i];
                ref var row = ref logical.At(id);
                var to = row.Start + m.Position;
                if (row.Native is not null || float.IsNaN(to.x) || float.IsNaN(to.y))
                {
                    StartTarget(id, in m, start, duration);
                    continue;
                }
                int slot = id * Width;
                if (changed[id] == 0) touched[touchedCount++] = id;
                if ((changed[id] & 1) == 0) initial[slot] = new Vector4(row.Position.x, 0);
                if ((changed[id] & 2) == 0) initial[slot + 1] = new Vector4(row.Position.y, 0);
                if ((changed[id] & (1 << (int)Property.Color)) == 0) initial[slot + (int)Property.Color] = row.Color;
                changed[id] |= Touched | PositionColor;
                if (pending[id] == 0) live[count++] = id;
                pending[id] |= PositionColor;
                joints[id].Mask = 0;
                // A zero-duration lane always samples To, including interrupts at the same timestamp.
                lanes[slot].Duration = lanes[slot + 1].Duration = lanes[slot + (int)Property.Color].Duration = 0;
                lanes[slot].To.x = to.x;
                lanes[slot + 1].To.x = to.y;
                lanes[slot + (int)Property.Color].To = m.Color;
            }
        }
        else if (m.Mask == OpacityBit && logical != null)
        {
            var tween = new VirtualTween { Start = start, Duration = duration, Ease = m.Ease, To = new Vector4(m.Opacity, 0) };
            for (int i = m.Targets == null ? m.Single : 0, end = m.Targets?.Length ?? m.End; i < end; i++)
            {
                int id = m.Targets == null ? i : m.Targets[i];
                ref var row = ref logical.At(id);
                int slot = id * Width + (int)Property.Opacity;
                if (changed[id] == 0) touched[touchedCount++] = id;
                tween.From.x = (pending[id] & OpacityBit) != 0 ? lanes[slot].To.x :
                    row.Native is null ? row.Opacity : row.Native.opacity;
                if ((changed[id] & OpacityBit) == 0) initial[slot] = tween.From;
                changed[id] |= Touched | OpacityBit;
                if (pending[id] == 0) live[count++] = id;
                pending[id] |= OpacityBit;
                lanes[slot] = tween;
            }
        }
        else if (m.Targets == null)
            for (int id = m.Single; id < m.End; id++) StartTarget(id, in m, start, duration);
        else foreach (int id in m.Targets) StartTarget(id, in m, start, duration);
    }

    private DecoState unused;
    private void StartTarget(int id, in Move m, double start, float duration)
    {
        ref var row = ref (logical == null ? ref unused : ref logical.At(id));
        var d = logical == null ? targets[id] : row.Native;
        if (changed[id] == 0) touched[touchedCount++] = id;
        changed[id] |= Touched;
        int slot = id * Width;
        if (m.Place)
        {
            changed[id] |= Placement;
            if (d is null) logical.Place(id, m.Placement);
            else d.SetPlacementType(m.Placement);
        }
        if ((m.Mask & 3) != 0)
        {
            var origin = d is null ? row.Start : d.startPos;
            if (m.Placement == DecPlacementType.LastPosition)
            {
                origin = d is null ? row.Position : d.pivotPosVec;
                if ((pending[id] & 1) != 0) origin.x = lanes[slot].Sample(start, out _).x;
                if ((pending[id] & 2) != 0) origin.y = lanes[slot + 1].Sample(start, out _).x;
            }
            Pair(id, slot, Property.X, d is null ? row.Position : d.pivotPosVec, origin + m.Position, start, duration, m.Ease);
        }
        if ((m.Mask & (3 << (int)Property.OffsetX)) != 0)
            Pair(id, slot, Property.OffsetX, d is null ? row.Offset : d.parallaxOffset, m.Offset, start, duration, m.Ease);
        if ((m.Mask & (3 << (int)Property.PivotX)) != 0)
            Pair(id, slot, Property.PivotX, d is null ? row.Pivot : d.pivotOffsetVec, m.Pivot, start, duration, m.Ease);
        if ((m.Mask & (1 << (int)Property.Rotation)) != 0)
            Scalar(id, slot + (int)Property.Rotation, Property.Rotation, d is null ? row.Rotation : d.rotAngle, m.Rotation, start, duration, m.Ease);
        if ((m.Mask & (3 << (int)Property.ScaleX)) != 0)
            Pair(id, slot, Property.ScaleX, d is null ? row.Scale : d.scaleVec, m.Scale, start, duration, m.Ease);
        if (m.ColorUsed) Set(id, slot + (int)Property.Color, Property.Color, d is null ? row.Color : d.color, m.Color, start, duration, m.Ease);
        if ((m.Mask & OpacityBit) != 0)
            Scalar(id, slot + (int)Property.Opacity, Property.Opacity, d is null ? row.Opacity : d.opacity, m.Opacity, start, duration, m.Ease);
        if (m.ParallaxUsed) Set(id, slot + (int)Property.Parallax, Property.Parallax, d is null ? row.Parallax : d.parallax.multiplier, m.Parallax, start, duration, m.Ease);
        if (m.Visible.HasValue)
        {
            changed[id] |= Visibility;
            if (d is not null) d.SetVisible(m.Visible.Value && !d.forceHide);
            else if (row.Visible != m.Visible.Value)
            {
                row.Visible = m.Visible.Value;
                if (pending[id] == 0) live[count++] = id;
                pending[id] |= Visibility;
            }
        }
        if (m.Depth.HasValue)
        {
            changed[id] |= Depth;
            if (d is null)
            {
                if (row.Depth != m.Depth.Value) logical.SetDepth(id, m.Depth.Value);
            }
            else if (seeking) depths[id] = m.Depth;
            else d.SetDepth(m.Depth.Value);
        }
        if (m.Image == null) return;
        var image = m.Image;
        if (d is null && !image.Crop.HasValue && !image.Smooth.HasValue && image.Mask != MaskingType.Mask)
        {
            if (image.File != null || image.Size.HasValue) logical.SetImage(id, image.File, image.Size);
            // Mask depths have no effect on a row that is not a mask.
            if (image.Mask.HasValue) logical.SetMask(id, image.Mask.Value);
            return;
        }
        if (d is scrVisualDecoration && image.File != null && !image.Size.HasValue &&
            !image.Crop.HasValue && !image.Smooth.HasValue && !image.Mask.HasValue &&
            !image.MaskDepth.HasValue && !image.Front.HasValue && !image.Back.HasValue)
        {
            changed[id] |= File;
            if (seeking) { files[id] = image.File; return; }
        }
        else
        {
            // Complex image changes depend on the previous sprite, crop and masking state.
            if (d is null) d = logical.Materialize(id);
            fullReset = true;
            FlushImage(id);
        }
        image.Apply(d);
    }

    private void Pair(int id, int slot, Property first, Vector2 from, Vector2 to, double start, float duration, Ease ease)
    {
        slot += (int)first;
        Scalar(id, slot, first, from.x, to.x, start, duration, ease);
        Scalar(id, slot + 1, first + 1, from.y, to.y, start, duration, ease);
    }

    private void Scalar(int id, int slot, Property prop, float from, float to, double start, float duration, Ease ease)
    {
        if (float.IsNaN(to)) return;
        int bit = 1 << (int)prop;
        if ((changed[id] & bit) == 0)
        {
            initial[slot] = new Vector4(from, 0, 0, 0);
            changed[id] |= bit;
        }
        if ((pending[id] & bit) != 0) from = lanes[slot].To.x;
        if (pending[id] == 0) live[count++] = id;
        pending[id] |= bit;
        if (logical != null) joints[id].Mask = 0;
        ref var lane = ref lanes[slot];
        lane.From = new Vector4(from, 0, 0, 0);
        lane.To = new Vector4(to, 0, 0, 0);
        lane.Start = start;
        lane.Duration = duration;
        lane.Ease = ease;
    }

    private void Set(int id, int slot, Property prop, Vector4 from, Vector4 to, double start, float duration, Ease ease)
    {
        // Kill(complete:true) supplies the next start value, even during seek.
        int bit = 1 << (int)prop;
        if ((changed[id] & bit) == 0)
        {
            initial[slot] = from;
            changed[id] |= bit;
        }
        if ((pending[id] & bit) != 0) from = lanes[slot].To;
        if (pending[id] == 0) live[count++] = id;
        pending[id] |= bit;
        if (logical != null) joints[id].Mask = 0;
        lanes[slot] = new VirtualTween { From = from, To = to, Start = start, Duration = duration, Ease = ease };
    }

    internal void Tick(double clock)
    {
        if (seeking)
        {
            int retained = 0;
            for (int j = 0; j < touchedCount; j++)
            {
                int i = touched[j];
                if (depths[i].HasValue)
                {
                    Native(i).SetDepth(depths[i].Value);
                    depths[i] = null;
                }
                FlushImage(i);
                // A rewind can restore a target without touching it again in the new prefix.
                if ((changed[i] & Touched) != 0) touched[retained++] = i;
                else changed[i] = 0;
            }
            touchedCount = retained;
            seeking = false;
        }
        if (logical != null && count != 0)
        {
            time = clock;
            evaluate ??= Evaluate;
            results ??= new DecoDirty[live.Length];
            // The pool may still be reading rows for a view.
            DecoBatch.Finish();
            DecoWorkers.Begin(evaluate, count);
            DecoWorkers.End();
        }
        Factor factor = default;
        int remaining = 0;
        for (int i = 0; i < count; i++)
        {
            int id = live[i];
            var result = logical == null ? OnMain : results[i];
            if ((result & Plain) != 0) DecoBatch.Note(id, result & DecoDirty.All);
            else if ((result & OnMain) != 0) TickNative(id, Native(id), clock, ref factor);
            else if ((result & DecoDirty.All) != 0) logical.Mark(id, result & DecoDirty.All);
            if ((result & OnMain) != 0 ? pending[id] != 0 : (result & Unfinished) != 0) live[remaining++] = id;
        }
        count = remaining;
    }

    // Runs on several threads. A target is live only once, and this writes nothing but that target's own entries.
    private unsafe void Evaluate(int start, int end)
    {
        double song = time;
        // Fades and moves of the same targets run on two clocks. One shared entry would miss on every switch.
        Factor factor = default, fade = default;
        fixed (int* livePtr = live, pendPtr = pending)
        fixed (DecoDirty* resPtr = results)
        fixed (VirtualTween* laneBase = lanes)
        for (int i = start; i < end; i++)
        {
            int id = livePtr[i], mask = pendPtr[id];
            ref var row = ref logical.At(id);
            if (row.Native is not null) { resPtr[i] = OnMain; continue; }
            var dirty = DecoDirty.None;
            if (mask == OpacityBit)
            {
                ref readonly var lane = ref laneBase[id * Width + (int)Property.Opacity];
                fade.Set(lane.Start, lane.Duration, lane.Ease, song);
                bool done = fade.Complete;
                if (done) pendPtr[id] &= ~OpacityBit;
                float value = done ? lane.To.x : fade.Before ? lane.From.x : lane.From.x + (lane.To.x - lane.From.x) * fade.Value;
                if (row.Opacity != value) { row.Opacity = value; dirty = DecoDirty.Color; }
            }
            else
            {
                int* pend = pendPtr + id;
                VirtualTween* slot = laneBase + id * Width;
                if ((mask & Turn) == Turn && Join(id, mask))
                {
                    ref readonly var joint = ref joints[id];
                    dirty = TickJoint(pend, in joint, ref row, song, ref factor);
                    mask &= ~joint.Mask;
                    if ((mask & ColorBit) != 0)
                    {
                        dirty |= TickColor(pend, in joint.Tint, ref row, song, ref fade);
                        mask &= ~ColorBit;
                    }
                }
                if (mask == PositionColor && slot[0].Duration == 0 && slot[1].Duration == 0 &&
                    slot[(int)Property.Color].Duration == 0)
                {
                    *pend &= ~PositionColor;
                    float x = slot[0].To.x, y = slot[1].To.x;
                    if (row.Position.x != x) { row.Position.x = x; dirty |= DecoDirty.Pose; }
                    if (row.Position.y != y) { row.Position.y = y; dirty |= DecoDirty.Pose; }
                    Color color = slot[(int)Property.Color].To;
                    if (row.Color.r != color.r || row.Color.g != color.g || row.Color.b != color.b || row.Color.a != color.a)
                    {
                        row.Color = color;
                        dirty |= DecoDirty.Color;
                    }
                    mask = 0;
                }
                else if ((mask & ColorBit) != 0)
                {
                    dirty |= TickColor(pend, in slot[(int)Property.Color], ref row, song, ref fade);
                    mask &= ~ColorBit;
                }
                if ((mask & OpacityBit) != 0)
                {
                    ref readonly var lane = ref slot[(int)Property.Opacity];
                    fade.Set(lane.Start, lane.Duration, lane.Ease, song);
                    bool done = fade.Complete;
                    if (done) *pend &= ~OpacityBit;
                    float value = done ? lane.To.x : fade.Before ? lane.From.x : lane.From.x + (lane.To.x - lane.From.x) * fade.Value;
                    if (row.Opacity != value) { row.Opacity = value; dirty |= DecoDirty.Color; }
                    mask &= ~OpacityBit;
                }
                if (mask != 0) dirty |= TickVirtual(mask, song, ref factor, slot, pend, ref row);
            }
            if (dirty != DecoDirty.None && DecoBatch.Steady(id, logical, in row, dirty, out bool shown))
                dirty = shown ? dirty | Plain : DecoDirty.None;
            resPtr[i] = pendPtr[id] != 0 ? dirty | Unfinished : dirty;
        }
    }

    private void TickNative(int id, scrDecoration d, double song, ref Factor factor)
    {
        int mask = pending[id] &= ~Visibility;
        var pos = d.pivotPosVec;
        var pivot = d.pivotOffsetVec;
        var scale = d.scaleVec;
        var offset = d.parallaxOffset;
        float angle = d.rotAngle;
        bool reposition = false, resize = false, rotate = false, shiftX = false, shiftY = false;
        uint bits = (uint)mask;
        while (bits != 0)
        {
            int p = DecoBatch.Pop(ref bits);
            var value = factor.Sample(in lanes[id * Width + p], song, out bool complete);
            if (complete) pending[id] &= ~(1 << p);
            switch ((Property)p)
            {
                case Property.X: pos.x = value.x; reposition = true; break;
                case Property.Y: pos.y = value.x; reposition = true; break;
                case Property.OffsetX: offset.x = value.x; shiftX = true; break;
                case Property.OffsetY: offset.y = value.x; shiftY = true; break;
                case Property.PivotX: pivot.x = value.x; reposition = true; break;
                case Property.PivotY: pivot.y = value.x; reposition = true; break;
                case Property.Rotation: angle = value.x; rotate = true; break;
                case Property.ScaleX: scale.x = value.x; resize = true; break;
                case Property.ScaleY: scale.y = value.x; resize = true; break;
                case Property.Color: d.SetColor(value); break;
                case Property.Opacity: d.SetOpacity(value.x); break;
                case Property.Parallax: d.parallax.multiplier = value; DecorationRuntimeFastPathModule.Wake(d); break;
            }
        }
        bool shift = shiftX || shiftY;
        if (!reposition && !resize && !rotate && !shift ||
            DecorationRuntimeFastPathModule.Defer(d, pos, pivot, scale, angle, offset, reposition, shift)) return;
        if (shift)
        {
            if (shiftX && shiftY && DecorationRuntimeFastPathModule.OffsetSafe)
            {
                d.parallaxOffset.x = offset.x;
                d.SetParallaxOffsetY(offset.y);
            }
            else
            {
                if (shiftX) d.SetParallaxOffsetX(offset.x);
                if (shiftY) d.SetParallaxOffsetY(offset.y);
            }
        }
        if (rotate) d.SetRotation(angle);
        if (reposition) d.SetPosition(pos, pivot);
        if (resize) d.SetScale(scale);
    }

    private scrDecoration Native(int id) => logical == null ? targets[id] : logical.At(id).Native;

    // Adjacent lanes and broadcast targets commonly share the exact tween clock. Lives for one tick, so song is fixed.
    private struct Factor
    {
        private double start;
        private float duration;
        private Ease ease;
        // The default clock has no duration, so it is already over.
        private bool running;
        internal bool Before;
        internal float Value;
        internal readonly bool Complete => !running;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Set(double from, float length, Ease curve, double song)
        {
            if (start != from || duration != length || ease != curve) Evaluate(from, length, curve, song);
        }

        private void Evaluate(double from, float length, Ease curve, double song)
        {
            start = from;
            duration = length;
            ease = curve;
            float elapsed = (float)(song - from);
            running = !(elapsed >= length || length <= 0);
            Before = elapsed <= 0;
            Value = !running || Before ? 0 : VirtualTween.Eval(curve, elapsed, length);
        }

        internal Vector4 Sample(in VirtualTween lane, double song, out bool complete)
        {
            Set(lane.Start, lane.Duration, lane.Ease, song);
            complete = Complete;
            return complete ? lane.To : Before ? lane.From : lane.From + (lane.To - lane.From) * Value;
        }
    }

    private bool Join(int id, int mask)
    {
        ref var j = ref joints[id];
        if (j.Mask != 0) return true;
        int slot = id * Width;
        ref readonly var x = ref lanes[slot];
        ref readonly var y = ref lanes[slot + (int)Property.Y];
        ref readonly var r = ref lanes[slot + (int)Property.Rotation];
        ref readonly var sx = ref lanes[slot + (int)Property.ScaleX];
        ref readonly var sy = ref lanes[slot + (int)Property.ScaleY];
        if (!Same(in x, in y) || !Same(in x, in r)) return false;
        bool resize = (mask & Resize) == Resize && Same(in x, in sx) && Same(in x, in sy);
        j.Start = x.Start; j.Duration = x.Duration; j.Ease = x.Ease;
        j.X = x.From.x; j.Y = y.From.x; j.Rotation = r.From.x; j.ScaleX = sx.From.x; j.ScaleY = sy.From.x;
        j.ToX = x.To.x; j.ToY = y.To.x; j.ToRotation = r.To.x; j.ToScaleX = sx.To.x; j.ToScaleY = sy.To.x;
        if ((mask & ColorBit) != 0) j.Tint = lanes[slot + (int)Property.Color];
        j.Mask = resize ? Turn | Resize : Turn;
        return true;

        static bool Same(in VirtualTween a, in VirtualTween b) =>
            a.Start == b.Start && a.Duration == b.Duration && a.Ease == b.Ease;
    }

    private static unsafe DecoDirty TickJoint(int* pend, in Joint j, ref DecoState row, double song, ref Factor factor)
    {
        factor.Set(j.Start, j.Duration, j.Ease, song);
        float x, y, rotation, scaleX, scaleY;
        if (factor.Complete)
        {
            *pend &= ~j.Mask;
            x = j.ToX; y = j.ToY; rotation = j.ToRotation; scaleX = j.ToScaleX; scaleY = j.ToScaleY;
        }
        else if (factor.Before)
        {
            x = j.X; y = j.Y; rotation = j.Rotation; scaleX = j.ScaleX; scaleY = j.ScaleY;
        }
        else
        {
            // The casts drop the extra precision that Unity's Mono keeps, which would make equal values compare unequal.
            float t = factor.Value;
            x = (float)(j.X + (j.ToX - j.X) * t);
            y = (float)(j.Y + (j.ToY - j.Y) * t);
            rotation = (float)(j.Rotation + (j.ToRotation - j.Rotation) * t);
            scaleX = (float)(j.ScaleX + (j.ToScaleX - j.ScaleX) * t);
            scaleY = (float)(j.ScaleY + (j.ToScaleY - j.ScaleY) * t);
        }
        if ((j.Mask & Resize) == 0) { scaleX = row.Scale.x; scaleY = row.Scale.y; }
        if (row.Position.x == x && row.Position.y == y && row.Rotation == rotation && row.Scale.x == scaleX && row.Scale.y == scaleY)
            return DecoDirty.None;
        // Equal zeros can differ in sign, so keep the stored one as a single write would.
        if (row.Position.x != x) row.Position.x = x;
        if (row.Position.y != y) row.Position.y = y;
        if (row.Rotation != rotation) row.Rotation = rotation;
        if (row.Scale.x != scaleX) row.Scale.x = scaleX;
        if (row.Scale.y != scaleY) row.Scale.y = scaleY;
        return DecoDirty.Pose;
    }

    private static unsafe DecoDirty TickColor(int* pend, in VirtualTween lane, ref DecoState row, double song, ref Factor factor)
    {
        factor.Set(lane.Start, lane.Duration, lane.Ease, song);
        Color color;
        if (factor.Complete)
        {
            *pend &= ~ColorBit;
            color = lane.To;
        }
        else if (factor.Before) color = lane.From;
        else
        {
            // Rounds after each step, as the Vector4 operators do.
            float t = factor.Value;
            color.r = (float)(lane.From.x + (float)((float)(lane.To.x - lane.From.x) * t));
            color.g = (float)(lane.From.y + (float)((float)(lane.To.y - lane.From.y) * t));
            color.b = (float)(lane.From.z + (float)((float)(lane.To.z - lane.From.z) * t));
            color.a = (float)(lane.From.w + (float)((float)(lane.To.w - lane.From.w) * t));
        }
        if (row.Color.r == color.r && row.Color.g == color.g && row.Color.b == color.b && row.Color.a == color.a) return DecoDirty.None;
        row.Color = color;
        return DecoDirty.Color;
    }

    private static unsafe DecoDirty TickVirtual(int mask, double song, ref Factor factor, VirtualTween* slot, int* pend, ref DecoState row)
    {
        DecoDirty dirty = DecoDirty.None;
        if ((mask & Visibility) != 0)
        {
            dirty = DecoDirty.Visibility;
            *pend &= ~Visibility;
            mask &= ~Visibility;
        }
        if (mask == 3)
        {
            ref readonly var lx = ref slot[0];
            ref readonly var ly = ref slot[1];
            if (lx.Start == ly.Start && lx.Duration == ly.Duration && lx.Ease == ly.Ease)
            {
                factor.Set(lx.Start, lx.Duration, lx.Ease, song);
                float x, y;
                if (factor.Complete) { *pend &= ~3; x = lx.To.x; y = ly.To.x; }
                else if (factor.Before) { x = lx.From.x; y = ly.From.x; }
                else
                {
                    float t = factor.Value;
                    x = (float)(lx.From.x + (lx.To.x - lx.From.x) * t);
                    y = (float)(ly.From.x + (ly.To.x - ly.From.x) * t);
                }
                if (row.Position.x != x) { row.Position.x = x; dirty |= DecoDirty.Pose; }
                if (row.Position.y != y) { row.Position.y = y; dirty |= DecoDirty.Pose; }
                return dirty;
            }
        }
        else if (mask == Resize)
        {
            ref readonly var sx = ref slot[(int)Property.ScaleX];
            ref readonly var sy = ref slot[(int)Property.ScaleY];
            if (sx.Start == sy.Start && sx.Duration == sy.Duration && sx.Ease == sy.Ease)
            {
                factor.Set(sx.Start, sx.Duration, sx.Ease, song);
                float x, y;
                if (factor.Complete) { *pend &= ~Resize; x = sx.To.x; y = sy.To.x; }
                else if (factor.Before) { x = sx.From.x; y = sy.From.x; }
                else
                {
                    float t = factor.Value;
                    x = (float)(sx.From.x + (sx.To.x - sx.From.x) * t);
                    y = (float)(sy.From.x + (sy.To.x - sy.From.x) * t);
                }
                if (row.Scale.x != x) { row.Scale.x = x; dirty |= DecoDirty.Pose; }
                if (row.Scale.y != y) { row.Scale.y = y; dirty |= DecoDirty.Pose; }
                return dirty;
            }
        }
        int done = 0;
        uint bits = (uint)mask;
        while (bits != 0)
        {
            int p = DecoBatch.Pop(ref bits);
            ref readonly var lane = ref slot[p];
            factor.Set(lane.Start, lane.Duration, lane.Ease, song);
            bool complete = factor.Complete, before = factor.Before;
            float t = factor.Value;
            if (complete) done |= 1 << p;
            if (p == (int)Property.Parallax)
            {
                float px, py;
                if (complete) { px = lane.To.x; py = lane.To.y; }
                else if (before) { px = lane.From.x; py = lane.From.y; }
                else
                {
                    px = (float)(lane.From.x + (float)((float)(lane.To.x - lane.From.x) * t));
                    py = (float)(lane.From.y + (float)((float)(lane.To.y - lane.From.y) * t));
                }
                if (row.Parallax.x != px || row.Parallax.y != py) { row.Parallax.x = px; row.Parallax.y = py; dirty |= DecoDirty.Pose; }
                continue;
            }
            float value = complete ? lane.To.x : before ? lane.From.x : (float)(lane.From.x + (lane.To.x - lane.From.x) * t);
            switch ((Property)p)
            {
                case Property.X: dirty |= Write(ref row.Position.x, value); break;
                case Property.Y: dirty |= Write(ref row.Position.y, value); break;
                case Property.OffsetX: dirty |= Write(ref row.Offset.x, value); break;
                case Property.OffsetY: dirty |= Write(ref row.Offset.y, value); break;
                case Property.PivotX: dirty |= Write(ref row.Pivot.x, value); break;
                case Property.PivotY: dirty |= Write(ref row.Pivot.y, value); break;
                case Property.Rotation: dirty |= Write(ref row.Rotation, value); break;
                case Property.ScaleX: dirty |= Write(ref row.Scale.x, value); break;
                case Property.ScaleY: dirty |= Write(ref row.Scale.y, value); break;
            }
        }
        if (done != 0) *pend &= ~done;
        return dirty;

        static DecoDirty Write(ref float field, float value, DecoDirty bit = DecoDirty.Pose)
        {
            if (field == value) return DecoDirty.None;
            field = value;
            return bit;
        }
    }

    private void FlushImage(int id)
    {
        if (files[id] == null) return;
        var image = (scrVisualDecoration)Native(id);
        image.SetSprite(image.manager.imageHolder.customSprites.GetValueOrDefault(files[id], null));
        files[id] = null;
    }

    internal void Reset(bool seek)
    {
        while (count > 0) pending[live[--count]] = 0;
        bool clear = generation != LevelLifecycle.DecorationGeneration || fullReset;
        if (seek && fullReset && generation == LevelLifecycle.DecorationGeneration)
            scnGame.suitableDecManager.ResetDecorations();
        int retained = 0;
        for (int i = 0; i < touchedCount; i++)
        {
            int id = touched[i];
            if (seeking) { depths[id] = null; files[id] = null; }
            var d = Native(id);
            if (d is null)
            {
                logical.Restore(id);
                changed[id] = 0;
                continue;
            }
            if (seek && clear) { changed[id] = 0; continue; }
            touched[retained++] = id;
            if (!seek) continue;
            int mask = changed[id] &= ~Touched;
            if (mask == 0) { retained--; continue; }
            var source = d.sourceLevelEvent;
            if ((mask & Placement) != 0) d.SetPlacementType(source.Get<DecPlacementType>("relativeTo"));
            if ((mask & Visibility) != 0) d.SetVisible(source.visible && !d.forceHide);
            if ((mask & Depth) != 0) depths[id] = source.GetInt("depth");
            if ((mask & File) != 0)
            {
                var image = (scrVisualDecoration)d;
                string file = source.GetString("decorationImage");
                if (!string.IsNullOrEmpty(file) && d.manager.imageHolder.customSprites.TryGetValue(file, out var sprite))
                {
                    if (sprite != null) files[id] = file;
                    else image.SetSprite(d.manager.notFoundSprite);
                }
                else image.SetSprite(d.manager.defaultSprite);
            }
            mask &= Depth - 1;
            if (mask == 0) continue;
            live[count++] = id;
            pending[id] = mask;
            for (int p = 0; mask != 0; p++, mask >>= 1)
            {
                if ((mask & 1) == 0) continue;
                int slot = id * Width + p;
                lanes[slot] = new VirtualTween { To = initial[slot] };
            }
        }
        touchedCount = retained;
        seeking = seek;
        if (seek) fullReset = false;
    }
}
