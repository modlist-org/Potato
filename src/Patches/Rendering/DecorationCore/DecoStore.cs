using System;
using System.Collections.Generic;
using ADOFAI;
using UnityEngine;

namespace Potato;

[Flags]
internal enum DecoDirty : ushort
{
    None=0, Pose=1, Color=2, Image=4, Order=8, Visibility=16, All=31
}

internal struct DecoState
{
    internal LevelEvent Source;
    internal scrDecoration Native;
    internal Sprite Sprite;
    internal Vector2 Start, Position, Pivot, Crop, Scale, Multiplier, TextureScale;
    internal Vector2 Parallax, Offset, Tile;
    // The position of the followed planet.
    internal Vector2 Anchor;
    internal float StartRotation, Rotation, Opacity;
    internal Color Color;
    internal DecPlacementType Placement;
    internal int Floor, Depth, Layer, SortingLayer, Order;
    internal bool Visible, ForceHide, LockRotation, LockScale, Smooth, Legacy;
    internal bool ChildPosition, ChildRotation, ChildScale, CanSwap;
    // A floor object, which has its own renderer, and one whose order follows its tile.
    internal bool External, Sync;
    internal DecorationBlendMode Blend;
    internal MaskingType Mask;
    internal readonly Vector2 World => Position + Anchor;
}

internal sealed partial class DecoStore
{
    internal static DecoStore Current { get; private set; }
    internal int Count => states.Length;
    internal ref DecoState At(int id) => ref states[id];

    private readonly DecoState[] states, initial;
    private readonly Dictionary<string, int[]> resolved = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> tags = new(StringComparer.Ordinal);
    private readonly Dictionary<LevelEvent, int> sources = new();
    private readonly List<int> union = new();
    private readonly int[] seen;
    private int generation;

    internal DecoStore(int count)
    {
        states = new DecoState[count];
        initial = new DecoState[count];
        seen = new int[count];
    }

    private static readonly char[] Space = { ' ' };
    private static readonly string[] Untagged = { "NO TAG" };

    private static string[] Split(string text)
    {
        if (string.IsNullOrEmpty(text)) return Untagged;
        var parts = text.Split(Space, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? Untagged : parts;
    }

    private string splitText;
    private string[] splitTags;

    internal void Index(int id, string text)
    {
        // Rows of one group often share the text itself.
        if (!ReferenceEquals(text, splitText)) (splitText, splitTags) = (text, Split(text));
        foreach (string tag in splitTags ?? Untagged)
        {
            if (!tags.TryGetValue(tag, out var list)) tags.Add(tag, list = new List<int>(1));
            if (list.Count == 0 || list[list.Count - 1] != id) list.Add(id);
        }
    }

    internal int[] Resolve(string expression)
    {
        expression ??= "";
        if (resolved.TryGetValue(expression, out var result)) return result;
        if (expression.IndexOf(' ') < 0)
            result = tags.TryGetValue(expression.Length == 0 ? "NO TAG" : expression, out var list)
                ? list.ToArray() : Array.Empty<int>();
        else
        {
            union.Clear();
            if (++generation == 0) { Array.Clear(seen, 0, Count); generation++; }
            foreach (string tag in Split(expression))
                if (tags.TryGetValue(tag, out var group))
                    foreach (int id in group)
                        if (seen[id] != generation)
                        {
                            seen[id] = generation;
                            union.Add(id);
                        }
            result = union.ToArray();
        }
        return resolved[expression] = result;
    }

    internal void Mark(int id, DecoDirty dirty)
    {
        DecoBatch.Dirty(id, dirty);
    }

    internal void Restore(int id)
    {
        if (states[id].Native is not null) return;
        states[id] = initial[id];
        Mark(id, DecoDirty.All);
    }

    private static bool CameraRelative(DecPlacementType p) => p is DecPlacementType.Camera or DecPlacementType.CameraAspect;

    private static void StartAt(ref DecoState s, DecPlacementType placement)
    {
        s.Placement = placement;
        float tileSize = ADOBase.controller.tileSize;
        s.Start = PositionField.Get<Vector2>(s.Source) * tileSize;
        if (placement == DecPlacementType.Tile)
            s.Start += (Vector2)VirtualTileRuntime.DecorationPose(s.Floor).Position;
        else if (CameraRelative(placement)) s.Start /= tileSize;
    }

    internal void Place(int id, DecPlacementType placement)
    {
        ref var s = ref states[id];
        if (s.Native is not null) { s.Native.SetPlacementType(placement); return; }
        StartAt(ref s, placement);
        Mark(id, DecoDirty.Pose);
    }

    internal void SetImage(int id, string file)
    {
        if (file == null) return;
        manager.imageHolder.customSprites.TryGetValue(file, out var image);
        ref var s = ref states[id];
        if (s.Native is scrVisualDecoration native) { native.SetSprite(image); return; }
        if (s.Native is scrParticleDecoration particle) { particle.SetSprite(image); return; }
        if (s.Native is not null) return;
        s.Sprite = image?.sprite;
        Mark(id, DecoDirty.Image | DecoDirty.Pose | DecoDirty.Visibility);
    }

    private static void Order(ref DecoState s, int depth)
    {
        s.Depth = depth;
        s.Layer = depth >= 0 ? 9 : 7;
        s.SortingLayer = SortingLayer.NameToID(depth >= 0 ? "Bg" : "Default");
        s.Order = unchecked((short)-depth);
    }

    internal void SetDepth(int id, int depth)
    {
        ref var s = ref states[id];
        if (s.Native is not null) { s.Native.SetDepth(depth); return; }
        if (s.Depth == depth) return;
        if (s.Sync) { s.Depth = depth; SyncDepth(ref s); }
        else Order(ref s, depth);
        Mark(id, DecoDirty.Order);
    }

    // Preflight keeps native: mask sources that change their mask settings, and hidden rows that a mask switch would show.
    internal void SetMask(int id, MaskingType type)
    {
        ref var s = ref states[id];
        if (s.Mask == type) return;
        s.Mask = type;
        Mark(id, DecoDirty.Order);
    }

    internal scrDecoration Materialize(int id)
    {
        if (states[id].Native is { } native) return native;
        if (groups != null && groups[id] is { } group)
        {
            group.Required = true;
            PublishGroups();
        }
        return states[id].Native ?? CreateNative(id, true);
    }

    private scrDecoration CreateNative(int id, bool replay, bool bulk = false)
    {
        ref var s = ref states[id];
        int index = 0;
        if (!bulk)
            for (int i = 0; i < id; i++) if (states[i].Native is not null) index++;
        var all = manager.allDecorations;
        int end = all.Count;
        bool previous = creating;
        creating = true;
        if (replay) replayFile = DecorationImageField.Get<string>(s.Source);
        try { manager.CreateDecoration(s.Source, out _); }
        finally { creating = previous; replayFile = null; }
        if (all.Count != end + 1 || all[end] is not { } d || d is not scrVisualDecoration && !s.External)
            throw new InvalidOperationException("Decoration prefab did not produce an image");
        if (!bulk && index != end)
        {
            all.RemoveAt(end);
            all.Insert(index, d);
            d.pivotTrans.SetSiblingIndex(index);
            foreach (string tag in d.tags)
            {
                var list = manager.taggedDecorations[tag];
                int before = 0;
                foreach (int other in tags[tag])
                {
                    if (other == id) break;
                    if (states[other].Native is not null) before++;
                }
                list.RemoveAt(list.Count - 1);
                list.Insert(before, d);
            }
        }
        if (replay) Replay(id, d, in s);
        RemoveObject(id);
        DecoBatch.Remove(id);
        initial[id] = default;
        s = new DecoState { Source = s.Source, Native = d };
        return d;
    }

    private void Replay(int id, scrDecoration d, in DecoState s)
    {
        var visual = d as scrVisualDecoration;
        if (visual && (visual.smoothing != s.Smooth || !ReferenceEquals(visual.spriteRenderer?.sprite, s.Sprite)))
        {
            visual.smoothing = s.Smooth;
            TextureManager.CustomSprite image = null;
            if (s.Sprite is not null)
                foreach (var item in manager.imageHolder.customSprites.Values)
                    if (ReferenceEquals(item?.sprite, s.Sprite)) { image = item; break; }
            visual.SetSprite(image);
        }
        if (d is scrObjectDecoration floor) objects?[id]?.Replay(floor, s.Opacity);
        d.textureScaleMultiplier = s.TextureScale;
        d.croppedPivotOffset = s.Crop;
        d.parallaxOffset = s.Offset;
        d.startPos = s.Start;
        d.startRot = s.StartRotation;
        d.forceHide = s.ForceHide;
        d.SetParallax(s.Parallax * 100f, s.Placement);
        d.parallax.multiplier_x = s.Parallax.x;
        d.parallax.multiplier_y = s.Parallax.y;
        d.SetPosition(s.Position, s.Pivot);
        d.SetRotation(s.Rotation);
        d.SetScale(s.Scale);
        d.SetDepth(s.Depth);
        d.SetColor(s.Color);
        d.SetOpacity(s.Opacity);
        if (visual) visual.SetMaskingType(s.Mask);
        d.SetVisible(s.Visible && !s.ForceHide);
    }
}
