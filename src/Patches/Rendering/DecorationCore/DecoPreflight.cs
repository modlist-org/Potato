using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using ADOFAI;
using UnityEngine;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed partial class DecoStore
{
    private static readonly EventField
        MaskingTypeField = new("maskingType"), BlendModeField = new("blendMode"), ComponentsField = new("components"),
        DecorationImageField = new("decorationImage"), PositionField = new("position"), HitboxField = new("hitbox"),
        FailHitboxField = new("failHitbox"), StickToFloorField = new("stickToFloor"),
        SyncFloorDepthField = new("syncFloorDepth"), RelativeToField = new("relativeTo"),
        EventTagField = new("eventTag"), DepthField = new("depth"), ScaleField = new("scale"),
        LockRotationField = new("lockRotation"), LockScaleField = new("lockScale"),
        ScaleMultiplierField = new("scaleMultiplier"), LockPosField = new("lockPos"), ParallaxField = new("parallax"),
        TagField = new("tag"), OpacityField = new("opacity"), VisibleField = new("visible"),
        DecTextField = new("decText"), MaskingTargetField = new("maskingTarget"), TargetTagField = new("targetTag"),
        DurationField = new("duration"), ImageSmoothingField = new("imageSmoothing"), RotationField = new("rotation"),
        PivotOffsetField = new("pivotOffset"), CropPivotOffsetField = new("cropPivotOffset"),
        OriginalSizeField = new("originalSize"), TileField = new("tile"), ObjectTypeField = new("objectType"), ParallaxOffsetField = new("parallaxOffset"),
        UseMaskingDepthField = new("useMaskingDepth"), MaskingFrontDepthField = new("maskingFrontDepth"),
        MaskingBackDepthField = new("maskingBackDepth"), TrackOpacityField = new("trackOpacity");

    private static bool ImageFile(string name) =>
        !string.IsNullOrEmpty(name) && name.IndexOf('<') < 0 &&
        !name.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase) &&
        (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));

    internal static bool Plain(LevelEvent e) => Basic(e) && MaskingTypeField.Get<MaskingType>(e) == MaskingType.None &&
        BlendModeField.Get<DecorationBlendMode>(e) == DecorationBlendMode.None &&
        string.IsNullOrWhiteSpace(ComponentsField.Get<string>(e));

    private static bool Basic(LevelEvent e) =>
        e.eventType == E.AddDecoration && ImageFile(DecorationImageField.Get<string>(e)) &&
        HitboxField.Get<HitboxType>(e) == HitboxType.None && !FailHitboxField.Get<bool>(e) &&
        !StickToFloorField.Get<bool>(e) && !SyncFloorDepthField.Get<bool>(e) &&
        RelativeToField.Get<DecPlacementType>(e) is DecPlacementType.Tile or DecPlacementType.Global or
            DecPlacementType.Camera or DecPlacementType.CameraAspect or DecPlacementType.RedPlanet or DecPlacementType.BluePlanet or DecPlacementType.GreenPlanet;

    // Mask depths only matter to mask sources. EditsMask keeps those native.
    private static bool NativeMove(LevelEvent e, bool legacy) =>
        OriginalSizeField.Used(e) || CropPivotOffsetField.Used(e) || ImageSmoothingField.Used(e) ||
        MaskingTypeField.Used(e) && (!legacy || MaskingTypeField.Get<MaskingType>(e) == MaskingType.Mask) ||
        !legacy && (UseMaskingDepthField.Used(e) || MaskingFrontDepthField.Used(e) || MaskingBackDepthField.Used(e)) ||
        RelativeToField.Used(e) && RelativeToField.Get<DecPlacementType>(e) is
            DecPlacementType.RedPlanet or DecPlacementType.BluePlanet or DecPlacementType.GreenPlanet;

    private static bool EditsMask(LevelEvent e) => MaskingTypeField.Used(e) || UseMaskingDepthField.Used(e) ||
        MaskingFrontDepthField.Used(e) || MaskingBackDepthField.Used(e);

    internal static int Slot(int depth) => (depth >= 0 ? 65536 : 0) | unchecked((ushort)-depth);

    internal enum Reject : byte
    {
        None, Text, Object, Particle, Mask, Blend, Components, Source, NativeReader, Move,
        MixedSlot, Missing, Sprite, Swap, Template, Lookup, Reload, IndexLimit
    }
    internal Reject[] Reasons { get; private set; }
    // Hidden rows that no event targets.
    private bool[] idle;
    internal int[] Cause { get; private set; }

    internal void RejectRow(int id, Reject reason, int source = -1)
    {
        if (Reasons[id] != Reject.None) return;
        Reasons[id] = reason;
        Cause[id] = source;
    }

    private sealed class Manifest
    {
        internal readonly Dictionary<int, (LevelEvent Source, bool Native, int? Depth)> Entries;
        internal readonly int Count;
        internal readonly bool Script;
        internal readonly List<(double Time, int Floor, long Key, int Source, float Duration)> Timeline = new();

        internal Manifest(VirtualFloorStore floors, bool edit = false)
        {
            Count = floors.SourceCount;
            Entries = new(edit ? 0 : Count);
            if (edit)
            {
                for (int i = 0; i < Count && !Script; i++)
                    Script = floors.Materialize(i) is { active: true, eventType: E.CallMethod };
                return;
            }
            var peers = new HashSet<int>();
            var known = new HashSet<E>((E[])Enum.GetValues(typeof(E)));
            var restricted = new HashSet<int>();
            foreach (var cmd in floors.Commands)
                if (cmd.Type == E.SetInputEvent || !known.Contains(cmd.Type)) peers.Add(cmd.FloorId);
            foreach (var cmd in floors.Commands)
            {
                if (cmd.BackgroundImage) continue;
                if (cmd.Manual || cmd.ConditionalMask != 0 || peers.Contains(cmd.FloorId))
                    restricted.Add(cmd.SourceId);
                if (cmd.Type == E.MoveDecorations) Timeline.Add((cmd.StartTime, cmd.FloorId, cmd.Key, cmd.SourceId, cmd.Duration));
            }
            Timeline.Sort();
            bool fallback = floors.Commands.Count == 0;
            for (int i = 0; i < Count; i++)
            {
                var e = floors.Materialize(i);
                if (!e.active) continue;
                if (e.eventType == E.CallMethod || fallback && (!known.Contains(e.eventType) ||
                    e.eventType is E.SetInputEvent or E.SetConditionalEvents or E.RepeatEvents)) Script = true;
                if (e.eventType is not (E.MoveDecorations or E.SetObject or E.SetParticle or E.SetFilterAdvanced or E.SetText)) continue;
                bool native = restricted.Contains(i) || fallback && !string.IsNullOrEmpty(EventTagField.Get<string>(e));
                Entries.Add(i, (e, native, e.eventType == E.MoveDecorations && DepthField.Used(e) ? DepthField.Get<int>(e) : null));
            }
        }
    }

    private static readonly ConditionalWeakTable<VirtualFloorStore, Manifest> manifests = new();

    internal static void CapturePreflight(VirtualFloorStore floors)
    {
        manifests.Remove(floors);
        manifests.Add(floors, new Manifest(floors));
    }

    private static Manifest Restrictions(VirtualFloorStore floors, bool edit = false)
    {
        if (edit) return new Manifest(floors, true);
        if (!manifests.TryGetValue(floors, out var result) || result.Count != floors.SourceCount)
            return new Manifest(floors);
        foreach (var pair in result.Entries)
            if (!ReferenceEquals(pair.Value.Source, floors.Materialize(pair.Key))) return new Manifest(floors);
        return result;
    }

    private static bool Locks(ref DecoState s)
    {
        var e = s.Source;
        var text = ComponentsField.Get<string>(e);
        if (string.IsNullOrWhiteSpace(text)) return true;
        var level = scnGame.instance?.levelData;
        if (level == null || level.version > 12 ||
            GDMiniJSON.Json.Deserialize("{" + text.Trim() + "}") is not Dictionary<string, object> { Count: 1 } root ||
            !root.TryGetValue("scrLockToCamera", out var component) ||
            component is not Dictionary<string, object> { Count: 3 } fields ||
            !fields.TryGetValue("lockRot", out var r) || r is not bool rotation ||
            !fields.TryGetValue("lockPos", out var p) || p is not bool position ||
            !fields.TryGetValue("lockScale", out var z) || z is not bool scale) return false;
        var size = ScaleField.Get<Vector2>(e);
        bool migratedRotation = rotation && Math.Abs(size.x - size.y) < .001f;
        if (LockRotationField.Get<bool>(e) != migratedRotation ||
            LockScaleField.Get<bool>(e) != scale || scale && ScaleMultiplierField.Get<float>(e) != level.camZoom / 240f ||
            !e.ContainsKey("lockPos") || LockPosField.Get<bool>(e) != position ||
            position && !ParallaxField.Get<Vector2>(e).Equals(new Vector2(100, 100))) return false;
        s.ChildPosition = position;
        s.ChildRotation = rotation;
        s.ChildScale = scale;
        return true;
    }

    private static Reject Own(ref DecoState s, bool legacy)
    {
        var e = s.Source;
        return e.eventType switch
        {
            E.AddText => Reject.Text,
            E.AddObject => Reject.Object,
            E.AddParticle => Reject.Particle,
            _ => !legacy && MaskingTypeField.Get<MaskingType>(e) != MaskingType.None ? Reject.Mask :
                !Basic(e) ? Reject.Source :
                MaskingTypeField.Get<MaskingType>(e) == MaskingType.Mask ?
                    string.IsNullOrWhiteSpace(ComponentsField.Get<string>(e)) ? Reject.None : Reject.Mask :
                !Locks(ref s) ? Reject.Components :
                BlendModeField.Get<DecorationBlendMode>(e) is not (DecorationBlendMode.None or
                    DecorationBlendMode.LinearDodge or DecorationBlendMode.Difference or DecorationBlendMode.Screen or
                    DecorationBlendMode.Overlay or DecorationBlendMode.SoftLight or DecorationBlendMode.Multiply) ? Reject.Blend : Reject.None
        };
    }

    // Position of the event that first moves each row, or null when nothing moves.
    internal int[] Ranks { get; private set; }

    private void Rank(Manifest manifest)
    {
        if (manifest.Timeline.Count == 0) return;
        Ranks = new int[Count];
        var groups = new HashSet<int[]>();
        int next = 0;
        foreach (var command in manifest.Timeline)
        {
            next++;
            if (!manifest.Entries.TryGetValue(command.Source, out var entry)) continue;
            // Resolve returns one array per expression.
            var ids = Resolve(TagField.Get<string>(entry.Source));
            if (!groups.Add(ids)) continue;
            foreach (int id in ids) if (Ranks[id] == 0) Ranks[id] = next;
        }
    }

    // Stock's mask switch shows a hidden image without moving it to its current position, and turns a mask into an image.
    // Neither matters while the image has no opacity, so follow both through the moves of those rows.
    private void FollowMasks(Manifest manifest, bool[] masked, bool[] hidden, bool[] source, bool[] inert)
    {
        bool any = false;
        for (int id = 0; id < Count; id++)
            any |= masked[id] &= source[id] || (hidden[id] || HideAll) && Reasons[id] == Reject.None;
        if (!any) return;
        void Exclude(int id, int cause)
        {
            if (source[id]) inert[id] = false;
            else RejectRow(id, Reject.Move, cause);
        }
        var visible = new bool[Count];
        var clear = new bool[Count];
        var loose = new bool[Count];
        for (int id = 0; id < Count; id++)
        {
            if (!masked[id]) continue;
            visible[id] = states[id].Source.visible && !HideAll;
            clear[id] = OpacityField.Get<float>(states[id].Source) == 0;
            if (manifest.Timeline.Count == 0) Exclude(id, -1);
        }
        foreach (var command in manifest.Timeline)
        {
            if (!manifest.Entries.TryGetValue(command.Source, out var entry)) continue;
            var e = entry.Source;
            bool opacity = OpacityField.Used(e), show = VisibleField.Used(e), mask = MaskingTypeField.Used(e);
            if (!opacity && !show && !mask) continue;
            foreach (int id in Resolve(TagField.Get<string>(e)))
            {
                if (!masked[id]) continue;
                if (opacity) clear[id] = command.Duration == 0 && OpacityField.Get<float>(e) == 0;
                if (show)
                {
                    visible[id] = VisibleField.Get<bool>(e) && !HideAll;
                    if (!source[id]) loose[id] = false;
                }
                if (mask) loose[id] = source[id] ? MaskingTypeField.Get<MaskingType>(e) != MaskingType.Mask : loose[id] || !visible[id];
                if (loose[id] && !clear[id] || entry.Native) Exclude(id, command.Source);
            }
        }
    }

    // Edit classifies the initial state only. Nothing moves until Play.
    internal bool[] Classify(VirtualFloorStore floors, bool legacy, bool edit = false)
    {
        Reasons = new Reject[Count];
        Cause = new int[Count];
        Slots = new();
        var inert = new bool[Count];
        // A stencil mask draws no colour, so it blocks its depth only when a move can turn it into an image.
        var source = new bool[Count];
        var masked = new bool[Count];
        var hidden = new bool[Count];
        idle = new bool[Count];
        var blended = new bool[Count];
        var independentScale = new bool[Count];
        var drawable = new HashSet<long>();
        var manifest = Restrictions(floors, edit);
        if (legacy && !edit && manager is not null) kit ??= FloorObjectKit.Create(manager);
        var text = manager?.prefab_textDecoration?.GetComponent<scrTextDecoration>()?.text;
        bool stockText = manager is null || text && text.material == text.defaultMaterial &&
            !text.GetComponent<UnityEngine.UI.Shadow>() && !text.GetComponent<UnityEngine.UI.Mask>();
        void Reserve(int id, int depth, bool canDraw)
        {
            int slot = Slot(depth);
            if (!Slots.TryGetValue(slot, out var ids)) Slots.Add(slot, ids = new());
            ids.Add(id);
            if (canDraw) drawable.Add(MemberKey(id, slot));
        }
        void ExcludeTag(string tag)
        {
            if (!string.IsNullOrEmpty(tag) && tags.TryGetValue(tag, out var group))
                foreach (int id in group) { inert[id] = false; RejectRow(id, Reject.NativeReader); }
        }
        for (int id = 0; id < Count; id++)
        {
            var e = states[id].Source;
            var own = Own(ref states[id], legacy);
            if (kit != null && FloorObject.Supports(e)) { own = Reject.None; states[id].External = true; }
            if (own != Reject.None) RejectRow(id, own);
            else if (manifest.Script) RejectRow(id, Reject.NativeReader);
            if (own == Reject.Text)
                inert[id] = stockText && OpacityField.Get<float>(e) == 0 && !(DecTextField.Get<string>(e) ?? "").Contains("<") &&
                    string.IsNullOrWhiteSpace(ComponentsField.Get<string>(e));
            hidden[id] = idle[id] = !e.visible;
            blended[id] = legacy && e.eventType == E.AddDecoration && BlendModeField.Get<DecorationBlendMode>(e) != DecorationBlendMode.None;
            // Particles lie under everything else of their depth, so they tie with nothing. Stock orders floor objects and images
            // by material IDs that start anew in each session, so a floor object blocks no image either.
            source[id] = inert[id] |= legacy && (own == Reject.Particle || IsObject(e) || e.eventType == E.AddDecoration && MaskingTypeField.Get<MaskingType>(e) == MaskingType.Mask);
            var size = own == Reject.None ? ScaleField.Get<Vector2>(e) : Vector2.one;
            Reserve(id, DepthField.Get<int>(e), Reasons[id] != Reject.None ||
                (edit ? size.x != 0 && size.y != 0 && OpacityField.Get<float>(e) != 0 : !size.Equals(Vector2.zero)));
        }
        for (int id = 0; id < Count; id++)
        {
            var e = states[id].Source;
            if (MaskingTypeField.Get<MaskingType>(e) == MaskingType.Mask)
                ExcludeTag(MaskingTargetField.Get<string>(e));
        }
        foreach (var entry in manifest.Entries)
        {
            var (e, native, depth) = entry.Value;
            if (e.eventType == E.SetFilterAdvanced) { ExcludeTag(TargetTagField.Get<string>(e)); continue; }
            bool move = e.eventType == E.MoveDecorations;
            bool exclude = native || !move || NativeMove(e, legacy), edits = move && EditsMask(e);
            bool scale = move && ScaleField.Used(e);
            bool zero = scale && DurationField.Get<float>(e) == 0 && ScaleField.Get<Vector2>(e).Equals(Vector2.zero);
            bool type = move && MaskingTypeField.Used(e), hides = move && VisibleField.Used(e) && !VisibleField.Get<bool>(e);
            bool mask = move && MaskingTypeField.Used(e) && MaskingTypeField.Get<MaskingType>(e) == MaskingType.Mask;
            // DecoStore.BeginTyped keeps their images virtual.
            bool typed = e.eventType is E.SetObject or E.SetParticle;
            foreach (int id in Resolve(TagField.Get<string>(e)))
            {
                idle[id] = false;
                if (typed && (states[id].Source.eventType == E.AddDecoration ||
                    states[id].External && (e.eventType == E.SetParticle || FloorObject.Accepts(e)))) continue;
                if (!source[id] && (e.eventType != E.SetText || (DecTextField.Get<string>(e) ?? "").Contains("<"))) inert[id] = false;
                masked[id] |= type;
                hidden[id] |= hides;
                states[id].CanSwap |= type;
                if (exclude || edits && source[id]) RejectRow(id, native ? Reject.NativeReader : Reject.Move, entry.Key);
                if (depth.HasValue) Reserve(id, depth.Value, !zero || exclude);
                else if (scale && !zero) independentScale[id] = true;
                if (mask) ExcludeTag(MaskingTargetField.Get<string>(states[id].Source));
            }
        }
        FollowMasks(manifest, masked, hidden, source, inert);
        Connect(inert, blended, independentScale, drawable, manifest);
        Rank(manifest);
        return CloseSlots();
    }

    private static void Setup(ref DecoState s, TextureManager.CustomSprite image, bool legacy, int count)
    {
        var e = s.Source;
        s.Sprite = image?.sprite;
        s.Legacy = legacy;
        s.Blend = BlendModeField.Get<DecorationBlendMode>(e);
        s.Mask = MaskingTypeField.Get<MaskingType>(e);
        s.Smooth = ImageSmoothingField.Get<bool>(e);
        s.Floor = Mathf.Clamp(e.floor, 0, count - 1);
        StartAt(ref s, RelativeToField.Get<DecPlacementType>(e));
        s.Position = s.Start;
        s.StartRotation = RotationField.Get<float>(e);
        s.Pivot = PivotOffsetField.Get<Vector2>(e) * (CameraRelative(s.Placement) ? 1f : ADOBase.controller.tileSize);
        s.Crop = CropPivotOffsetField.Get<Vector2>(e) / 100f;
        s.Scale = ScaleField.Get<Vector2>(e) / 100f;
        s.Multiplier = Vector2.one * (ScaleMultiplierField.TryGet(e, out float multiplier) ? multiplier : e.Get("scaleMultiplier", 1f));
        Vector2 size = OriginalSizeField.Get<Vector2>(e);
        s.TextureScale = size.x == 0 || size.y == 0 ? Vector2.one :
            new Vector2(size.x / image.texture.width, size.y / image.texture.height);
        s.Tile = TileField.Get<Vector2>(e);
        s.LockRotation = LockRotationField.Get<bool>(e);
        s.LockScale = LockScaleField.Get<bool>(e);
        Vector2 parallax = ParallaxField.Get<Vector2>(e);
        s.Parallax = .01f * parallax;
        if (parallax != Vector2.zero) s.Offset = ParallaxOffsetField.Get<Vector2>(e) * ADOBase.controller.tileSize;
        s.Color = s.External ? Color.white : e.GetColor("color");
        s.Opacity = (s.External ? TrackOpacityField : OpacityField).Get<float>(e) / 100f;
        s.Visible = e.visible && !HideAll;
        Order(ref s, DepthField.Get<int>(e));
        s.Sync = s.External && SyncFloorDepthField.Get<bool>(e);
        if (s.Sync) SyncDepth(ref s);
    }

    private readonly Dictionary<string, TextureManager.CustomSprite> refreshed = new(StringComparer.Ordinal);

    private string[] files;

    // ReloadAssets frees every sprite without a mark, including swap images no row shows yet.
    internal static void Retain(TextureManager holder)
    {
        if (Current?.files == null || !ReferenceEquals(Current.manager.imageHolder, holder)) return;
        foreach (string name in Current.files)
            if (holder.customSprites.TryGetValue(name, out var image) && image != null) image.inUse = true;
    }

    private bool[] Prepare(scnGame game, VirtualFloorStore floors, bool edit)
    {
        bool legacy = ADOBase.controller.disableV15Features;
        var eligible = Classify(floors, legacy, edit);
        var editor = ADOBase.editor;
        if (!SystemInfo.supports32bitsIndexBuffer)
            foreach (var ids in Slots.Values)
                if (ids.Count > 16383)
                    foreach (var id in ids) RejectRow(id, Reject.IndexLimit);
        var loaded = refreshed;
        string directory = Path.GetDirectoryName(game.levelPath);
        TextureManager.CustomSprite Load(string name)
        {
            if (!loaded.TryGetValue(name, out var image))
            {
                loaded.Add(name, image = game.imgHolder.GetOrAddSprite(name, Path.Combine(directory, name), out var status));
                if (editor) editor.UpdateImageLoadResult(name, status);
            }
            return image;
        }
        for (int id = 0; id < Count; id++)
        {
            ref var s = ref states[id];
            if (!eligible[id])
            {
                if (editor && s.Source.eventType is E.AddDecoration or E.AddParticle &&
                    DecorationImageField.Get<string>(s.Source) is { Length: > 0 } file &&
                    !file.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase)) Load(file);
                continue;
            }
            if (s.External)
            {
                Setup(ref s, null, legacy, floors.Count);
                if (s.Multiplier.x == 0 || !MeshChunkBuilder.Finite(s.Opacity)) RejectRow(id, Reject.Object);
                continue;
            }
            var image = Load(DecorationImageField.Get<string>(s.Source));
            if (image == null || !image.sprite || !image.texture)
            {
                RejectRow(id, Reject.Missing);
                // A row that never shows blocks no image of its depth.
                if (!edit && idle[id]) groups[id] = null;
                continue;
            }
            Setup(ref s, image, legacy, floors.Count);
            if (!DecoBatch.Supports(in s)) RejectRow(id, Reject.Sprite);
            else if (!DecoBatch.PrepareBlend(manager, in s)) RejectRow(id, Reject.Template);
        }
        // Some compact sources never enter scnGame.events. Include native swaps too.
        for (int i = 0; i < floors.SourceCount; i++)
        {
            var e = floors.Materialize(i);
            if (e.eventType != E.MoveDecorations || !DecorationImageField.Used(e)) continue;
            string name = DecorationImageField.Get<string>(e);
            if (string.IsNullOrEmpty(name)) continue;
            var image = Load(name);
            if (edit) continue;
            foreach (int id in Resolve(TagField.Get<string>(e)))
            {
                if (!eligible[id] || states[id].External) continue;
                states[id].CanSwap = true;
                var next = states[id];
                next.Sprite = image?.sprite;
                if (!ImageFile(name) || !DecoBatch.Supports(in next)) RejectRow(id, Reject.Swap, i);
            }
        }
        files = new string[loaded.Count];
        loaded.Keys.CopyTo(files, 0);
        return CloseSlots();
    }
}
