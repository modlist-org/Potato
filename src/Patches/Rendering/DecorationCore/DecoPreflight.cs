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
        MaskingTargetField = new("maskingTarget"), TargetTagField = new("targetTag"),
        DurationField = new("duration"), ImageSmoothingField = new("imageSmoothing"), RotationField = new("rotation"),
        PivotOffsetField = new("pivotOffset"), CropPivotOffsetField = new("cropPivotOffset"),
        OriginalSizeField = new("originalSize"), TileField = new("tile"), ObjectTypeField = new("objectType"), ParallaxOffsetField = new("parallaxOffset"),
        UseMaskingDepthField = new("useMaskingDepth"), MaskingFrontDepthField = new("maskingFrontDepth"),
        MaskingBackDepthField = new("maskingBackDepth"), TrackOpacityField = new("trackOpacity"),
        ColorField = new("color");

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

    // The components that a chart adds can be anything. These two only move an image or switch it off.
    private static bool LeavesMaterial(string components)
    {
        if (string.IsNullOrWhiteSpace(components)) return true;
        if (GDMiniJSON.Json.Deserialize("{" + components.Trim() + "}") is not Dictionary<string, object> root) return false;
        foreach (string name in root.Keys) if (name is not ("scrLockToCamera" or "scrDisableIfMinimumVFX")) return false;
        return true;
    }

    // scrObjectDecoration.SetDepth sorts a planet only in a chart without old tweens, and a player bubble never. Both then stay in
    // the sorting layer of the players' planets, where no image is.
    private static bool Unsorted(LevelEvent e) => e.eventType == E.AddObject && ObjectTypeField.Get<ObjectDecorationType>(e) switch
    {
        ObjectDecorationType.Planet => given is { } known ? known.LegacyTween : scnGame.instance?.levelData?.legacyTween == true,
        ObjectDecorationType.PlayerBubble => true,
        _ => false
    };

    // Mask depths only matter to mask sources. EditsMask keeps those native.
    private static bool NativeMove(LevelEvent e) =>
        OriginalSizeField.Used(e) || CropPivotOffsetField.Used(e) || ImageSmoothingField.Used(e) ||
        MaskingTypeField.Used(e) && MaskingTypeField.Get<MaskingType>(e) == MaskingType.Mask ||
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
            var restricted = new HashSet<int>();
            var cmds = floors.Commands;
            for (int i = 0, n = cmds.Count; i < n; i++)
            {
                var cmd = cmds[i];
                if (cmd.Type == E.SetInputEvent || !EventRouteTable.IsKnown(cmd.Type)) peers.Add(cmd.FloorId);
            }
            bool hasPeers = peers.Count != 0;
            for (int i = 0, n = cmds.Count; i < n; i++)
            {
                var cmd = cmds[i];
                if (cmd.BackgroundImage) continue;
                if (cmd.Manual || cmd.ConditionalMask != 0 || hasPeers && peers.Contains(cmd.FloorId))
                    restricted.Add(cmd.SourceId);
                if (cmd.Type == E.MoveDecorations) Timeline.Add((cmd.StartTime, cmd.FloorId, cmd.Key, cmd.SourceId, cmd.Duration));
            }
            Timeline.Sort(static (a, b) =>
            {
                int c = a.Time.CompareTo(b.Time);
                if (c != 0) return c;
                c = a.Floor.CompareTo(b.Floor);
                if (c != 0) return c;
                c = a.Key.CompareTo(b.Key);
                if (c != 0) return c;
                c = a.Source.CompareTo(b.Source);
                return c != 0 ? c : a.Duration.CompareTo(b.Duration);
            });
            bool fallback = cmds.Count == 0, hasRestricted = restricted.Count != 0;
            for (int i = 0; i < Count; i++)
            {
                var e = floors.Materialize(i);
                if (!e.active) continue;
                var type = e.eventType;
                if (type == E.CallMethod || fallback && (!EventRouteTable.IsKnown(type) ||
                    type is E.SetInputEvent or E.SetConditionalEvents or E.RepeatEvents)) Script = true;
                if (type is not (E.MoveDecorations or E.SetObject or E.SetParticle or E.SetFilterAdvanced or E.SetText)) continue;
                bool native = hasRestricted && restricted.Contains(i) || fallback && !string.IsNullOrEmpty(EventTagField.Get<string>(e));
                Entries.Add(i, (e, native, type == E.MoveDecorations && DepthField.Used(e) ? DepthField.Get<int>(e) : null));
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

    private static bool Locks(ref DecoState s, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var e = s.Source;
        var (version, camZoom) = given is { } known ? (known.Version, known.CamZoom) :
            scnGame.instance?.levelData is { } level ? (level.version, level.camZoom) : (int.MaxValue, 0);
        if (version > 12 ||
            GDMiniJSON.Json.Deserialize("{" + text.Trim() + "}") is not Dictionary<string, object> { Count: 1 } root ||
            !root.TryGetValue("scrLockToCamera", out var component) ||
            component is not Dictionary<string, object> { Count: 3 } fields ||
            !fields.TryGetValue("lockRot", out var r) || r is not bool rotation ||
            !fields.TryGetValue("lockPos", out var p) || p is not bool position ||
            !fields.TryGetValue("lockScale", out var z) || z is not bool scale) return false;
        var size = ScaleField.Get<Vector2>(e);
        bool migratedRotation = rotation && Math.Abs(size.x - size.y) < .001f;
        if (LockRotationField.Get<bool>(e) != migratedRotation ||
            LockScaleField.Get<bool>(e) != scale || scale && ScaleMultiplierField.Get<float>(e) != camZoom / 240f ||
            !e.ContainsKey("lockPos") || LockPosField.Get<bool>(e) != position ||
            position && !ParallaxField.Get<Vector2>(e).Equals(new Vector2(100, 100))) return false;
        s.ChildPosition = position;
        s.ChildRotation = rotation;
        s.ChildScale = scale;
        return true;
    }

    private static Reject Own(ref DecoState s)
    {
        var e = s.Source;
        return e.eventType switch
        {
            E.AddText => Reject.Text,
            E.AddObject => Reject.Object,
            E.AddParticle => Reject.Particle,
            _ => !Basic(e) ? Reject.Source :
                MaskingTypeField.Get<MaskingType>(e) == MaskingType.Mask ?
                    string.IsNullOrWhiteSpace(ComponentsField.Get<string>(e)) ? Reject.None : Reject.Mask :
                !Locks(ref s, ComponentsField.Get<string>(e)) ? Reject.Components :
                BlendModeField.Get<DecorationBlendMode>(e) is not (DecorationBlendMode.None or
                    DecorationBlendMode.LinearDodge or DecorationBlendMode.Difference or DecorationBlendMode.Screen or
                    DecorationBlendMode.Overlay or DecorationBlendMode.SoftLight or DecorationBlendMode.Multiply) ? Reject.Blend : Reject.None
        };
    }

    // Position of the event that first moves each row, or null when nothing moves.
    internal int[] Ranks { get; private set; }
    // The same for each depth that an event moves a row to. A chart can use its rows again and again, each time at another depth.
    private Dictionary<long, int> memberRanks = new();

    internal int Rank(int id, int slot) => memberRanks.TryGetValue(MemberKey(id, slot), out int rank) ? rank : Ranks[id];

    private void Rank(Manifest manifest)
    {
        if (manifest.Timeline.Count == 0) return;
        Ranks = new int[Count];
        var groups = new HashSet<int[]>();
        int next = 0, budget = 1_000_000;
        foreach (var command in manifest.Timeline)
        {
            next++;
            if (!manifest.Entries.TryGetValue(command.Source, out var entry)) continue;
            // Resolve returns one array per expression.
            var ids = Resolve(TagField.Get<string>(entry.Source));
            if (entry.Depth.HasValue && budget >= 0 && (budget -= ids.Length) >= 0)
            {
                int slot = Slot(entry.Depth.Value);
                foreach (int id in ids) memberRanks.TryAdd(MemberKey(id, slot), next);
            }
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

    private static bool StockText(scrDecorationManager manager)
    {
        if (given is { } known) return known.StockText;
        var text = manager?.prefab_textDecoration?.GetComponent<scrTextDecoration>()?.text;
        return manager is null || text && text.material.renderQueue == 3000;
    }

    // Edit classifies the initial state only. Nothing moves until Play.
    internal bool[] Classify(VirtualFloorStore floors, bool edit = false, bool interleave = true, bool? floorObjects = null)
    {
        Reasons = new Reject[Count];
        Cause = new int[Count];
        Slots = new();
        ties = null;
        var inert = new bool[Count];
        // A mask draws no colour, so it blocks its depth only when a move can turn it into an image.
        var source = new bool[Count];
        var masked = new bool[Count];
        var hidden = new bool[Count];
        idle = new bool[Count];
        var blended = blending = new bool[Count];
        var independentScale = new bool[Count];
        var drawable = new HashSet<long>(Count);
        var manifest = Restrictions(floors, edit);
        if (manager is not null && floorObjects == null) kit ??= FloorObjectKit.Create(manager);
        bool withKit = floorObjects ?? kit != null;
        bool stockText = StockText(manager);
        layered = interleave ? new bool[Count] : null;
        int lastSlot = int.MinValue;
        HashSet<int> lastSlotIds = null;
        void Reserve(int id, int depth, bool canDraw)
        {
            int slot = Slot(depth);
            if (slot != lastSlot || lastSlotIds == null)
            {
                if (!Slots.TryGetValue(slot, out lastSlotIds)) Slots.Add(slot, lastSlotIds = new());
                lastSlot = slot;
            }
            lastSlotIds.Add(id);
            if (canDraw) drawable.Add(MemberKey(id, slot));
        }
        void ExcludeTag(string tag)
        {
            if (!string.IsNullOrEmpty(tag) && tags.TryGetValue(tag, out var group))
                foreach (int id in group)
                {
                    if (source[id]) inert[id] = false;
                    RejectRow(id, Reject.NativeReader);
                }
        }
        List<int> maskSources = null;
        for (int id = 0; id < Count; id++)
        {
            var e = states[id].Source;
            var type = e.eventType;
            Reject own;
            bool isAddDeco = type == E.AddDecoration;
            DecorationBlendMode blendMode = DecorationBlendMode.None;
            MaskingType maskType = MaskingType.None;
            string comp = null;
            bool compRead = false, syncDepth = false, syncRead = false;
            string img = null;
            bool imgRead = false;
            if (type == E.AddText) own = Reject.Text;
            else if (type == E.AddObject) own = Reject.Object;
            else if (type == E.AddParticle) own = Reject.Particle;
            else if (!isAddDeco) own = Reject.Source;
            else
            {
                img = DecorationImageField.Get<string>(e); imgRead = true;
                bool basic = ImageFile(img) &&
                    HitboxField.Get<HitboxType>(e) == HitboxType.None && !FailHitboxField.Get<bool>(e) &&
                    !StickToFloorField.Get<bool>(e) && ((syncRead = true) && !(syncDepth = SyncFloorDepthField.Get<bool>(e))) &&
                    RelativeToField.Get<DecPlacementType>(e) is DecPlacementType.Tile or DecPlacementType.Global or
                        DecPlacementType.Camera or DecPlacementType.CameraAspect or DecPlacementType.RedPlanet or DecPlacementType.BluePlanet or DecPlacementType.GreenPlanet;
                maskType = MaskingTypeField.Get<MaskingType>(e);
                blendMode = BlendModeField.Get<DecorationBlendMode>(e);
                if (!basic) own = Reject.Source;
                else if (maskType == MaskingType.Mask)
                {
                    comp = ComponentsField.Get<string>(e); compRead = true;
                    own = string.IsNullOrWhiteSpace(comp) ? Reject.None : Reject.Mask;
                }
                else
                {
                    comp = ComponentsField.Get<string>(e); compRead = true;
                    own = !Locks(ref states[id], comp) ? Reject.Components :
                        blendMode is not (DecorationBlendMode.None or
                            DecorationBlendMode.LinearDodge or DecorationBlendMode.Difference or DecorationBlendMode.Screen or
                            DecorationBlendMode.Overlay or DecorationBlendMode.SoftLight or DecorationBlendMode.Multiply) ? Reject.Blend : Reject.None;
                }
            }
            if (withKit && type == E.AddObject && FloorObject.Supports(e)) { own = Reject.None; states[id].External = true; }
            if (own != Reject.None) RejectRow(id, own);
            else if (manifest.Script) RejectRow(id, Reject.NativeReader);
            hidden[id] = idle[id] = !e.visible;
            blended[id] = isAddDeco && blendMode != DecorationBlendMode.None;
            // Particles lie under everything else of their depth and text lies on top, so they tie with nothing. Stock orders the floor
            // objects and images of an old chart by material IDs that start anew in each session, so a floor object blocks no image either.
            if (!isAddDeco) maskType = MaskingTypeField.Get<MaskingType>(e);
            if (maskType == MaskingType.Mask) (maskSources ??= new()).Add(id);
            source[id] = IsObject(e) || isAddDeco && maskType == MaskingType.Mask;
            inert[id] = source[id] || own == Reject.Particle || Unsorted(e) || edit && !e.visible && Planet(e) ||
                interleave && own == Reject.Text && stockText && string.IsNullOrWhiteSpace(ComponentsField.Get<string>(e));
            if (layered != null && isAddDeco && blendMode == DecorationBlendMode.None)
            {
                if (own == Reject.None) layered[id] = true;
                else
                {
                    if (!syncRead) syncDepth = SyncFloorDepthField.Get<bool>(e);
                    if (!syncDepth)
                    {
                        if (!compRead) comp = ComponentsField.Get<string>(e);
                        if (!imgRead) img = DecorationImageField.Get<string>(e);
                        layered[id] = LeavesMaterial(comp) && img?.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase) != true;
                    }
                }
            }
            var size = own == Reject.None ? ScaleField.Get<Vector2>(e) : Vector2.one;
            Reserve(id, DepthField.Get<int>(e), Reasons[id] != Reject.None ||
                (edit ? e.visible && size.x != 0 && size.y != 0 && OpacityField.Get<float>(e) != 0 : !size.Equals(Vector2.zero)));
        }
        if (maskSources != null)
            for (int i = 0; i < maskSources.Count; i++)
                ExcludeTag(MaskingTargetField.Get<string>(states[maskSources[i]].Source));
        foreach (var entry in manifest.Entries)
        {
            var (e, native, depth) = entry.Value;
            if (e.eventType == E.SetFilterAdvanced) { ExcludeTag(TargetTagField.Get<string>(e)); continue; }
            bool move = e.eventType == E.MoveDecorations;
            bool exclude = native || !move || NativeMove(e), edits = move && EditsMask(e);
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
                masked[id] |= type && states[id].Source.eventType == E.AddDecoration;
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

    private void Setup(ref DecoState s, TextureManager.CustomSprite image, int count)
    {
        var e = s.Source;
        float tileSize = ADOBase.controller.tileSize;
        s.Sprite = image?.sprite;
        s.Blend = BlendModeField.Get<DecorationBlendMode>(e);
        s.Mask = MaskingTypeField.Get<MaskingType>(e);
        s.Smooth = ImageSmoothingField.Get<bool>(e);
        s.Floor = Mathf.Clamp(e.floor, 0, count - 1);
        StartAt(ref s, RelativeToField.Get<DecPlacementType>(e));
        s.Position = s.Start;
        s.StartRotation = RotationField.Get<float>(e);
        s.Pivot = PivotOffsetField.Get<Vector2>(e) * (CameraRelative(s.Placement) ? 1f : tileSize);
        s.Crop = CropPivotOffsetField.Get<Vector2>(e) / 100f;
        s.Scale = ScaleField.Get<Vector2>(e) / 100f;
        s.Multiplier = Vector2.one * ScaleMultiplierField.Get(e, 1f);
        Vector2 size = OriginalSizeField.Get<Vector2>(e);
        s.TextureScale = size.x == 0 || size.y == 0 ? Vector2.one :
            new Vector2(size.x / PaddedImages.Width(image.texture), size.y / PaddedImages.Height(image.texture));
        s.Tile = TileField.Get<Vector2>(e);
        s.LockRotation = LockRotationField.Get<bool>(e);
        s.LockScale = LockScaleField.Get<bool>(e);
        Vector2 parallax = ParallaxField.Get<Vector2>(e);
        s.Parallax = .01f * parallax;
        if (parallax != Vector2.zero) s.Offset = ParallaxOffsetField.Get<Vector2>(e) * tileSize;
        s.Color = s.External ? Color.white : ColorField.TryGet(e, out string hex)
            ? hex == "ffffff" || hex == "FFFFFF" ? Color.white : RDUtils.HexToColor(hex)
            : e.GetColor("color");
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

    private bool[] Prepare(scnGame game, VirtualFloorStore floors, bool edit, bool[] known = null)
    {
        var eligible = known ?? Classify(floors, edit, Main.Settings.InterleaveNativeImages);
        if (!edit && known == null) Plan.Save(this, floors, eligible);
        var editor = ADOBase.editor;
        if (!SystemInfo.supports32bitsIndexBuffer)
            foreach (var ids in Slots.Values)
                if (ids.Count > 16383)
                    foreach (var id in ids) RejectRow(id, Reject.IndexLimit);
        var loaded = refreshed;
        string directory = Path.GetDirectoryName(game.levelPath);
        if (editor) EditorSession.CheckImages(game.imgHolder, directory);
        HashSet<int> missing = null;
        string lastName = null;
        TextureManager.CustomSprite lastImage = null;
        TextureManager.CustomSprite Load(string name)
        {
            if (lastName != null && (ReferenceEquals(name, lastName) || string.Equals(name, lastName, StringComparison.Ordinal)))
                return lastImage;
            if (!loaded.TryGetValue(name, out var image))
            {
                loaded.Add(name, image = game.imgHolder.GetOrAddSprite(name, Path.Combine(directory, name), out var status));
                if (editor) editor.UpdateImageLoadResult(name, status);
            }
            lastName = name;
            return lastImage = image;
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
                Setup(ref s, null, floors.Count);
                if (s.Multiplier.x == 0 || !DecoBatch.Finite(s.Opacity)) RejectRow(id, Reject.Object);
                continue;
            }
            var image = Load(DecorationImageField.Get<string>(s.Source));
            if (image == null || !image.sprite || !image.texture)
            {
                RejectRow(id, Reject.Missing);
                // The game shows its default image instead, except while the editor plays.
                var e = s.Source;
                if (!edit && idle[id] || (edit || preparing.HasValue) && (!e.visible || OpacityField.Get<float>(e) == 0)) (missing ??= new()).Add(id);
                continue;
            }
            Setup(ref s, image, floors.Count);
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
                if (image != null && image.sprite) missing?.Remove(id);
                if (!eligible[id] || states[id].External) continue;
                states[id].CanSwap = true;
                var next = states[id];
                next.Sprite = image?.sprite;
                if (!ImageFile(name) || !DecoBatch.Supports(in next)) RejectRow(id, Reject.Swap, i);
            }
        }
        // These draw nothing, so they block no image of their depth.
        if (missing != null) foreach (int id in missing) groups[id] = null;
        files = new string[loaded.Count];
        loaded.Keys.CopyTo(files, 0);
        return CloseSlots();
    }
}
