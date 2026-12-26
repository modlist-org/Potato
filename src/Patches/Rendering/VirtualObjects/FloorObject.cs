using System;
using System.Collections.Generic;
using ADOFAI;
using DG.Tweening;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Potato;

// What scrFloor and FloorMesh keep for a floor object.
internal struct FloorLook
{
    internal float Angle, IconAngle, Speed, Period;
    internal bool Midspin, RedSwirl, Gray, Flipped, Outline;
    internal TrackStyle Style;
    internal CustomFloorIcon Icon;
    internal FloorDecorationColorType Mode;
    internal Color First, Second;
}

// Shared by the floor objects of one store.
internal sealed class FloorObjectKit
{
    internal readonly RDConstants Assets = ADOBase.gc;
    internal readonly Material Material;
    internal readonly Vector3 Scale;
    private readonly bool inset, hex;
    private readonly FloorTemplateCache templates = new();
    private readonly Dictionary<(float, float, float, bool, bool), Mesh> meshes = new();

    private FloorObjectKit(FloorMeshRenderer body)
    {
        Material = body.GetComponent<MeshRenderer>().sharedMaterial;
        Scale = body.transform.localScale;
        inset = body.floorMesh._useFInset2;
        hex = body.floorMesh._isHexagon;
        templates.BeginPass();
    }

    // Null when the prefab is not a flat, unturned mesh, or the level replaces the floor material.
    internal static FloorObjectKit Create(scrDecorationManager manager)
    {
        var prefab = manager.prefab_objectDecoration ? manager.prefab_objectDecoration.GetComponent<scrObjectDecoration>() : null;
        var body = prefab && prefab.floorObject ? prefab.floorObject.GetComponent<FloorMeshRenderer>() : null;
        if (!body || !body.floorMesh || body.floorMesh.gameObject != body.gameObject || !body.TryGetComponent<MeshRenderer>(out var renderer) ||
            !renderer.sharedMaterial || renderer.sharedMaterial.renderQueue != 3000 || !prefab.floor || !prefab.floor.isFake ||
            Quaternion.Angle(body.transform.localRotation, Quaternion.identity) > 0 ||
            body.transform.parent != prefab.pivotTrans || ADOBase.customLevel is not { } level || level.customWorldMaterial) return null;
        return new FloorObjectKit(body);
    }

    // shortcut: every step of an angle tween keeps its mesh until the store goes, as stock's static cache does.
    // Reuse one mesh per row if a chart tweens many angles.
    internal Mesh Shape(in FloorLook look)
    {
        VirtualFloorRenderer.Dimensions(ADOBase.controller.baseFloorDimensions, new FloorSample { LengthMult = 1, WidthMult = 1 },
            look.Style, out float width, out float length);
        var key = (look.Angle, width, length, look.Midspin, look.Style == TrackStyle.Gems);
        if (meshes.TryGetValue(key, out var mesh)) return mesh;
        var source = templates.Get(-180, 180 - look.Angle, width, length, look.Midspin ? 3 : 40, look.Style == TrackStyle.Gems, hex, inset);
        mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, vertices = source.Vertices, colors = source.Colors, uv = source.UV0, uv2 = source.UV1 };
        mesh.SetIndices(source.Indices, MeshTopology.Triangles, 0);
        mesh.UploadMeshData(true);
        return meshes[key] = mesh;
    }

    internal void Dispose()
    {
        foreach (var mesh in meshes.Values) Object.Destroy(mesh);
        meshes.Clear();
    }
}

// One bare renderer in place of the prefab with its scrFloor, colliders, glow and borders.
internal sealed class FloorObject
{
    private static readonly int Main = Shader.PropertyToID("_MainTex"), Tile = Shader.PropertyToID("_TileTex"),
        TileScale = Shader.PropertyToID("_TileScale"), Ratio = Shader.PropertyToID("_TextureRatio"), Perlin = Shader.PropertyToID("_PerlinTex"),
        ShadowTune = Shader.PropertyToID("_ShadowTune"), ShadowColor = Shader.PropertyToID("_ShadowColor"), IsSprite = Shader.PropertyToID("_Sprite"),
        IconTex = Shader.PropertyToID("_IconTex"), OutlineTex = Shader.PropertyToID("_IconOutlineTex"), IconScale = Shader.PropertyToID("_IconScale"),
        IconFlipped = Shader.PropertyToID("_IconFlipped"), IconAngle = Shader.PropertyToID("_IconAngle"), IconColor = Shader.PropertyToID("_IconColor");
    internal static readonly int Offset = Shader.PropertyToID("_UV2Offset");

    internal readonly int Id;
    internal FloorLook Look;
    private readonly FloorObjectKit kit;
    private readonly GameObject owner;
    private readonly Transform transform;
    private readonly MeshFilter filter;
    private readonly Material material;
    private readonly float sink;
    internal readonly MeshRenderer Renderer;
    internal readonly Vector4 Texture = new(UnityEngine.Random.value, UnityEngine.Random.value, UnityEngine.Random.value, UnityEngine.Random.value);
    internal Color Color;
    internal Tween Tint, Turn, IconTurn;
    private Color drawnColor;
    private float drawnOpacity = float.NaN;
    private int frame = -1;
    private bool painted, tinted;
    private int layer = -1, sorting, order;
    private Vector2 world, scale, shift, local;
    private float angle = float.NaN;

    internal FloorObject(int id, FloorObjectKit kit, Transform parent, float sink)
    {
        Id = id;
        this.kit = kit;
        this.sink = sink;
        owner = new GameObject("Floor object") { hideFlags = HideFlags.DontSave };
        transform = owner.transform;
        transform.SetParent(parent, false);
        filter = owner.AddComponent<MeshFilter>();
        Renderer = owner.AddComponent<MeshRenderer>();
        Renderer.enabled = false;
        Renderer.shadowCastingMode = ShadowCastingMode.Off;
        Renderer.receiveShadows = false;
        material = new Material(kit.Material) { hideFlags = HideFlags.HideAndDontSave };
        material.SetVector(Offset, Texture);
        Renderer.sharedMaterial = material;
    }

    private static readonly EventField ObjectType = new("objectType"), TrackType = new("trackType"), TrackAngle = new("trackAngle"),
        ColorType = new("trackColorType"), Period = new("trackColorAnimDuration"), StyleField = new("trackStyle"), IconField = new("trackIcon"),
        IconAngleField = new("trackIconAngle"), FlippedField = new("trackIconFlipped"), RedSwirl = new("trackRedSwirl"),
        Gray = new("trackGraySetSpeedIcon"), Bpm = new("trackSetSpeedIconBpm"), Glow = new("trackGlowEnabled"), Outlines = new("trackIconOutlines"),
        Opacity = new("trackOpacity"), Components = new("components"), Stick = new("stickToFloor"), RelativeTo = new("relativeTo");

    internal static bool IsFloor(LevelEvent e) =>
        e.eventType == LevelEventType.AddObject && ObjectType.Get<ObjectDecorationType>(e) == ObjectDecorationType.Floor;

    // A portal spawns particles and a checkpoint needs its component. Volume reads the audio tracker.
    private static bool Draws(CustomFloorIcon icon) => icon is not (CustomFloorIcon.Portal or CustomFloorIcon.Checkpoint);

    internal static bool Supports(LevelEvent e) =>
        IsFloor(e) && string.IsNullOrWhiteSpace(Components.Get<string>(e)) && !Stick.Get<bool>(e) && !Glow.Get<bool>(e) &&
        Draws(IconField.Get<CustomFloorIcon>(e)) && ColorType.Get<FloorDecorationColorType>(e) != FloorDecorationColorType.Volume &&
        RelativeTo.Get<DecPlacementType>(e) != DecPlacementType.LastPosition;

    // Whether Apply covers everything that this SetObject event does to a floor.
    internal static bool Accepts(LevelEvent e) =>
        !Opacity.Used(e) && !(Glow.Used(e) && Glow.Get<bool>(e)) && !(IconField.Used(e) && !Draws(IconField.Get<CustomFloorIcon>(e))) &&
        !(ColorType.Used(e) && ColorType.Get<FloorDecorationColorType>(e) == FloorDecorationColorType.Volume);

    // scrDecoration.Setup.
    internal void Reset(LevelEvent e)
    {
        Stop();
        Look = new FloorLook
        {
            Midspin = TrackType.Get<FloorDecorationType>(e) == FloorDecorationType.Midspin, Style = StyleField.Get<TrackStyle>(e),
            Icon = IconField.Get<CustomFloorIcon>(e), IconAngle = IconAngleField.Get<float>(e), Flipped = FlippedField.Get<bool>(e),
            RedSwirl = RedSwirl.Get<bool>(e), Gray = Gray.Get<bool>(e), Outline = Outlines.Get<bool>(e),
            Speed = Bpm.Get<float>(e) / ADOBase.conductor.bpm
        };
        Look.Angle = Look.Midspin ? 360 : TrackAngle.Get<float>(e);
        var color = e.GetColor("trackColor");
        Color = Color.white;
        Paint(ColorType.Get<FloorDecorationColorType>(e), color, e.GetColor("secondaryTrackColor"), Length(Period.Get<float>(e)));
        if (Look.Mode == FloorDecorationColorType.Single) Color = color;
        painted = false;
    }

    private static float Length(float duration) => duration / ADOBase.conductor.song.pitch;

    // scrFloor.ColorFloor, except for the tween of a single colour.
    private void Paint(FloorDecorationColorType mode, Color first, Color second, float period)
    {
        (Look.Mode, Look.First, Look.Second, Look.Period) = (mode, first, second, period);
        if (mode == FloorDecorationColorType.Single) return;
        if (mode == FloorDecorationColorType.Rainbow)
        {
            Color.RGBToHSV(first, out _, out float s, out float v);
            Color = Color.HSVToRGB(0, s, v).WithAlpha(Color.a);
        }
        else Color = first;
    }

    // ffxSetObjectPlus.StartEffect. The same tweens keep the same timing.
    internal void Apply(ffxSetObjectPlus fx)
    {
        if (fx.trackAngleUsed)
        {
            Turn?.Kill(true);
            Turn = DOTween.To(() => Look.Angle, x => { Look.Angle = x; painted = false; }, fx.trackAngle, fx.duration).SetEase(fx.ease).Done();
        }
        if (fx.trackColorTypeUsed || fx.trackColorUsed || fx.secondaryTrackColorUsed || fx.trackColorAnimDurationUsed)
        {
            Tint?.Kill(true);
            var first = fx.trackColorUsed ? fx.trackColor : Look.First;
            Paint(fx.trackColorTypeUsed ? fx.trackColorType : Look.Mode, first, fx.secondaryTrackColorUsed ? fx.secondaryTrackColor : Look.Second,
                fx.trackColorAnimDurationUsed ? Length(fx.trackColorAnimDuration) : Look.Period);
            if (Look.Mode == FloorDecorationColorType.Single)
            {
                var current = Color;
                Tint = DOTween.To(() => current, x => current = x, first, fx.duration).OnUpdate(() => Color = current).SetEase(fx.ease);
            }
        }
        if (fx.trackStyleUsed) Look.Style = fx.trackStyle;
        if (fx.trackRedSwirlUsed) Look.RedSwirl = fx.trackRedSwirl;
        if (fx.trackIconUsed || fx.trackGraySetSpeedIconUsed || fx.trackRedSwirlUsed)
        {
            if (fx.trackIconUsed) Look.Icon = fx.trackIcon;
            Look.Gray = fx.trackGraySetSpeedIconUsed ? fx.trackGraySetSpeedIcon : fx.floor && fx.floor.graySetSpeedIcon;
            Look.Speed = 100f / ADOBase.conductor.bpm;
        }
        if (fx.trackIconAngleUsed)
        {
            IconTurn?.Kill(true);
            IconTurn = DOTween.To(() => Look.IconAngle, x => { Look.IconAngle = x; painted = false; }, fx.trackIconAngle, fx.duration)
                .SetEase(fx.ease).Done();
        }
        if (fx.trackIconFlippedUsed) Look.Flipped = fx.trackIconFlipped;
        if (fx.trackIconOutlinesUsed) Look.Outline = fx.trackIconOutlines;
        painted = false;
    }

    // scrFloor.Update.
    private void Animate()
    {
        float time = Time.time;
        switch (Look.Mode)
        {
            case FloorDecorationColorType.Glow:
                Color = Color.Lerp(Look.First, Look.Second, (1f - Mathf.Cos(MathF.PI * 2f * (time / Look.Period))) / 2f);
                break;
            case FloorDecorationColorType.Blink:
                Color = Color.Lerp(Look.First, Look.Second, time % Look.Period / Look.Period);
                break;
            case FloorDecorationColorType.Switch:
                Color = time % Look.Period < Look.Period / 2f ? Look.First : Look.Second;
                break;
            case FloorDecorationColorType.Rainbow:
                Color.RGBToHSV(Color, out _, out float s, out float v);
                Color = Color.HSVToRGB(time / Look.Period % 1f, s, v).WithAlpha(Color.a);
                break;
        }
        if (Look.Gray || !Persistence.animateSpeedChange || !Speeds(Look.Icon, out _, out bool twice)) { Frame(-1); return; }
        float beat = 60f / (ADOBase.conductor.bpm * Look.Speed), song = (float)ADOBase.conductor.songposition_minusi;
        Frame((song - beat * 2f * Mathf.Floor(song / (beat * 2f)) < beat ? 3 : 1) + (twice ? 5 : 0));
        void Frame(int next)
        {
            if (frame == next) return;
            frame = next;
            painted = false;
        }
    }

    private static bool Speeds(CustomFloorIcon icon, out bool rabbit, out bool twice)
    {
        rabbit = icon is CustomFloorIcon.Rabbit or CustomFloorIcon.DoubleRabbit;
        twice = icon is CustomFloorIcon.DoubleRabbit or CustomFloorIcon.DoubleSnail;
        return rabbit || icon is CustomFloorIcon.Snail or CustomFloorIcon.DoubleSnail;
    }

    private (Sprite Icon, Sprite Outline) Icon()
    {
        var gc = kit.Assets;
        if (Speeds(Look.Icon, out bool rabbit, out bool twice))
        {
            var frames = rabbit ? gc.rabbitSpritesArr : gc.snailSpritesArr;
            if (Look.Gray) return (frames[twice ? 5 : 0], null);
            if (frame >= 0) return (frames[frame], frames[frame + 1]);
        }
        return Look.Icon switch
        {
            CustomFloorIcon.Rabbit => (gc.sprIconRabbit, gc.sprOutlineRabbit),
            CustomFloorIcon.DoubleRabbit => (gc.sprIconDoubleRabbit, gc.sprOutlineDoubleRabbit),
            CustomFloorIcon.Snail => (gc.sprIconSnail, gc.sprOutlineSnail),
            CustomFloorIcon.DoubleSnail => (gc.sprIconDoubleSnail, gc.sprOutlineDoubleSnail),
            CustomFloorIcon.Swirl => (Look.RedSwirl ? gc.sprIconSwirlRed : gc.sprIconSwirlBlue, gc.sprOutlineSwirl),
            CustomFloorIcon.HoldArrowShort => (gc.sprIconHoldArrowShort, gc.sprOutlineHoldArrowShort),
            CustomFloorIcon.HoldArrowLong => (gc.sprIconHoldArrowLong, gc.sprOutlineHoldArrowLong),
            CustomFloorIcon.HoldReleaseShort => (gc.sprIconHoldReleaseShort, gc.sprOutlineHoldReleaseShort),
            CustomFloorIcon.HoldReleaseLong => (gc.sprIconHoldReleaseLong, gc.sprOutlineHoldReleaseLong),
            CustomFloorIcon.MultiPlanetTwo => (gc.sprIconMultiPlanetTwo, gc.sprOutlineMultiPlanetTwo),
            CustomFloorIcon.MultiPlanetThreeMore => (gc.sprIconMultiPlanetThreeMore, gc.sprOutlineMultiPlanetThreeMore),
            _ => (null, null)
        };
    }

    // scrFloor.SetTrackStyle and UpdateIconSprite.
    private void Paint()
    {
        painted = true;
        var gc = kit.Assets;
        bool standard = Look.Style == TrackStyle.Standard, gems = Look.Style == TrackStyle.Gems;
        var tile = gems ? gc.tex_gem : standard ? gc.tex_floorTileDefault : gc.tex_floorTileNone;
        material.SetTexture(Main, Look.Style switch
        {
            TrackStyle.Basic => gc.tex_floorEdgeBasic,
            TrackStyle.Minimal => gc.tex_floorEdgeMinimal,
            TrackStyle.Neon => gc.tex_floorEdgeNeon,
            TrackStyle.NeonLight => gc.tex_floorEdgeNeonLight,
            _ => gc.tex_floorEdgeDefault
        });
        material.SetTexture(Tile, tile);
        material.SetFloat(TileScale, 10);
        material.SetFloat(Ratio, (float)tile.width / tile.height);
        material.SetTexture(Perlin, standard ? gc.tex_perlinDefault : gc.tex_perlinNone);
        material.SetFloat(ShadowTune, standard || gems ? 1.23f : 1);
        material.SetColor(ShadowColor, standard || gems ? new Color(0, 0, 0, .45f) :
            Look.Style is TrackStyle.Neon or TrackStyle.NeonLight ? new Color(1, 1, 1, .35f) : Color.clear);
        material.SetInt(IsSprite, gems ? 1 : 0);
        var (icon, outline) = Icon();
        if (!Look.Outline) outline = null;
        material.SetTexture(IconTex, icon ? icon.texture : gc.tex_clear);
        material.SetTexture(OutlineTex, outline ? outline.texture : gc.tex_clear);
        var sized = outline ? outline : icon;
        if (sized) material.SetFloat(IconScale, sized.texture.width / sized.pixelsPerUnit);
        material.SetInt(IconFlipped, Look.Flipped ? 1 : 0);
        material.SetFloat(IconAngle, -Look.IconAngle * (MathF.PI / 180f));
        var mesh = kit.Shape(Look);
        if (filter.sharedMesh == mesh) return;
        filter.sharedMesh = mesh;
        // Unity sorts equal orders by distance first. Only the box moves away from the camera, not the mesh.
        var box = mesh.bounds;
        box.center += Vector3.forward * sink;
        Renderer.localBounds = box;
    }

    internal bool Show(in DecoState s)
    {
        bool visible = s.Visible && !s.ForceHide && s.Opacity != 0;
        if (Renderer.enabled != visible) Renderer.enabled = visible;
        return visible;
    }

    internal void Place(in DecoState s, in DecoBatch.Pose pose)
    {
        Animate();
        if (!painted) Paint();
        if (!tinted || !drawnColor.Equals(Color)) material.SetColor(scrFloor.ShaderProperty_Color, drawnColor = Color);
        tinted = true;
        if (drawnOpacity != s.Opacity)
        {
            drawnOpacity = s.Opacity;
            material.SetFloat(scrFloor.ShaderProperty_Alpha, s.Opacity);
            material.SetColor(IconColor, new Color(1, 1, 1, s.Opacity));
        }
        if (layer != s.Layer) owner.layer = layer = s.Layer;
        if (sorting != s.SortingLayer) Renderer.sortingLayerID = sorting = s.SortingLayer;
        if (order != s.Order) Renderer.sortingOrder = order = s.Order;
        DecoBatch.Place(s, pose, out var nextWorld, out var nextScale, out float nextAngle, out var nextShift);
        if (angle == nextAngle && world.Equals(nextWorld) && scale.Equals(nextScale) && shift.Equals(nextShift) && local.Equals(s.World)) return;
        (world, scale, angle, shift, local) = (nextWorld, nextScale, nextAngle, nextShift, s.World);
        transform.localPosition = local;
        transform.rotation = Quaternion.Euler(0, 0, angle);
        transform.localScale = new Vector3(scale.x, scale.y, 1);
        transform.position = new Vector3(world.x, world.y, transform.position.z);
        transform.position = transform.TransformPoint(shift);
        transform.localScale = new Vector3(scale.x * kit.Scale.x, scale.y * kit.Scale.y, 1);
    }

    // Gives a new native object the current look.
    internal void Replay(scrObjectDecoration d, float opacity)
    {
        Stop();
        d.SetFloorMidspin(Look.Midspin);
        d.SetFloorAngle(Look.Angle);
        d.SetFloorColor(Look.First, Look.Second, Look.Mode, Look.Period * ADOBase.conductor.song.pitch);
        d.floor.SetColor(Color);
        d.SetFloorStyle(Look.Style);
        d.SetFloorRedSwirl(Look.RedSwirl);
        d.floor.outline = Look.Outline;
        d.floor.SetIconFlipped(Look.Flipped);
        d.SetFloorIcon(Look.Icon, Look.Gray, Look.Speed * ADOBase.conductor.bpm);
        // shortcut: scrFloor.Start turns the icon back to 0 and picks new texture offsets one frame later, as in stock after a load.
        d.SetFloorIconAngle(Look.IconAngle);
        d.floor.floorRenderer.material.SetVector(Offset, Texture);
        // Stock sets this one in LateUpdate, which can come after the next picture.
        d.floor.floorRenderer.material.SetFloat(scrFloor.ShaderProperty_Alpha, opacity);
    }

    // Finished tweens go back to DOTween, so a kept reference must not be killed later.
    private void Stop()
    {
        foreach (var tween in new[] { Tint, Turn, IconTurn }) if (tween is { active: true }) tween.Kill();
        Tint = Turn = IconTurn = null;
    }

    internal void Dispose()
    {
        Stop();
        if (owner) Object.DestroyImmediate(owner);
        if (material) Object.Destroy(material);
    }
}
