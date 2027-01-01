using System;
using System.Collections.Generic;
using ADOFAI;
using UnityEngine;
using static Potato.Scalar;
using State = Potato.VirtualDrawBuffers.State;
using Template = Potato.FloorTemplateCache.Template;

namespace Potato;

internal sealed partial class VirtualFloorStore
{
    // Explicit track effects can bring distant or overlapping tiles into view.
    internal bool AnimatedTrack => Ranges.Count != 0 || animations.Count > 1 ||
        baseAnimation.In is not (TrackAnimationType.None or TrackAnimationType.Fade) ||
        baseAnimation.Out is not (TrackAnimationType2.None or TrackAnimationType2.Fade);

    // ImportTiming changes times and hold duration, not positions or hold distance.
    internal bool TimeCulled
    {
        get
        {
            foreach (var a in animations)
                if (a.In == TrackAnimationType.Fade || a.Out == TrackAnimationType2.Fade) return true;
            return false;
        }
    }

    internal bool StaticTrack
    {
        get
        {
            if (Holds.Count != 0 || Ranges.Count != 0) return false;
            foreach (var a in animations)
                if (a.In != TrackAnimationType.None || a.Out != TrackAnimationType2.None) return false;
            foreach (var p in paints)
                if (p.Mode is not (TrackColorType.Single or TrackColorType.Stripes) || p.Texture >= 0) return false;
            return true;
        }
    }

    internal TrackStyle InitialStyle(int id) => paints[StyleAt(id).Paint].Style;

    // Test the whole lifetime, including MoveTrack/Recolor ranges not yet activated.
    internal bool StaticBody(int id)
    {
        if ((flags[id] & (HasHold | HasTaps | Free)) != 0) return false;
        ref readonly var run = ref StyleAt(id);
        var anim = animations[run.Animation];
        var paint = paints[run.Paint];
        if (anim.In != TrackAnimationType.None || anim.Out != TrackAnimationType2.None ||
            paint.Texture >= 0 || paint.Mode is not (TrackColorType.Single or TrackColorType.Stripes)) return false;
        for (var node = root; node != null; node = id < node.Center ? node.Left : node.Right)
            if (node.Low[0].Descriptor.Lo <= id && node.High[0].Descriptor.Hi >= id) return false;
        return true;
    }
}

internal sealed partial class VirtualFloorRenderer : IDisposable
{
    private struct Glow
    {
        internal Template Mesh;
        internal Color Initial;
        internal Texture Texture;
        internal Material Material;
        internal Matrix4x4 Local;
        internal int Layer, Sorting;

        internal static Glow From(SpriteRenderer renderer, float scale = 0)
        {
            if (!renderer || !renderer.enabled || !renderer.sprite) return default;
            var sprite = renderer.sprite;
            var vertices = sprite.vertices;
            var uv = sprite.uv;
            var mesh = new Template(vertices.Length, vertices, Array.ConvertAll(sprite.triangles, i => (int)i));
            for (int i = 0; i < vertices.Length; i++) mesh.Set(i, vertices[i], uv[i]);
            var t = renderer.transform;
            var size = t.localScale;
            if (scale > 0) size.x = size.y = scale;
            if (renderer.flipX) size.x *= -1;
            if (renderer.flipY) size.y *= -1;
            var position = t.localPosition;
            // ApplyEventsToFloors flattens the parent's Z scale.
            position.z = 0;
            return new Glow
            {
                Mesh = mesh, Material = renderer.sharedMaterial, Initial = renderer.color,
                Texture = sprite.texture, Layer = renderer.gameObject.layer, Sorting = renderer.sortingLayerID,
                Local = Matrix4x4.TRS(position, t.localRotation, size)
            };
        }
    }

    private VirtualFloorStore store;
    private BoundsHierarchy tree;
    private FloorTemplateCache templates;
    private VirtualDrawBuffers buffers;
    private readonly OverdrawBudgetGrid grid = new();
    private int generation, floorLayer, floorSorting, mask, pixelWidth, pixelHeight;
    private int activeFrame, activePass, replayFrame, replayVersion;
    private double replaySong;
    private bool replayPass;
    private Camera activeCamera;
    private RDConstants gc;
    private Glow top, bottom;
    private readonly Dictionary<int, LightState> lights = new();
    private int lightEpoch;

    // scnGame applies SetOpacity to every custom floor. That locks sprite/style writes,
    // including SetToRandomColor on hits. LateUpdate writes only the top renderer.
    internal struct LightState
    {
        internal Color Top;
        private float opacity, multiplier;
        private int visible, pass;
        private bool initialized, written;

        // Two pages, or a page and the dynamic path, can hold one light. A second sample would count as another camera.
        internal bool Once(int serial)
        {
            if (pass == serial) return false;
            pass = serial;
            return true;
        }

        internal void Sample(Color initial, int frame, bool exposed, bool hold, float alpha, float glow)
        {
            if (!initialized) Top = initial;
            if ((hold || initialized && (visible == frame - 1 || visible == frame && written)) &&
                (!written || opacity != alpha || multiplier != glow))
            {
                Top = LightColor(alpha, glow);
                opacity = alpha;
                multiplier = glow;
                written = true;
            }
            if (exposed) { initialized = true; visible = frame; }
        }

        // Further samples with these inputs change nothing but the last visible frame.
        internal readonly bool Settled(float alpha, float glow) => written && opacity == alpha && multiplier == glow;
        internal readonly int Seen => initialized ? visible : int.MinValue;
        internal void Touch(int frame) { if (frame > visible) visible = frame; }
    }

    // The stock light is a SpriteRenderer, which clamps its colour. Track opacity alone can reach 10000%.
    internal static Color LightColor(float opacity, float glow) => new(1, 1, 1, Mathf.Clamp01(opacity * glow * .8f));
    private Vector2 dimensions;
    private bool inset, hex, customShadow, animateSpeed;
    private float bpm;
    private EditorView editor;
    private LevelEventType eventIcon;
    private bool comment, cacheValid, staticTrack, canReplay, cacheLights;
    private int lastEpoch, lastRevision, lastHit, lastCheckpoint, lastSelection, lastPortal, lastOffsets;
    private Matrix4x4 lastView;
    private TileFlashStyle lastStyle;
    private LevelEventType lastFilter;
    private Color lastVfx;
    private bool lastNumbers, lastComments, lastGimmicks, lastTrial, lastPure, lastSwirl;
    private const int StaticPages = VirtualRenderLimits.Bodies / BoundsHierarchy.LeafSize;
    private readonly Dictionary<int, ulong> packedByLeaf = new(FloorInstances.MaxPages);
    private bool[] eligible;
    private bool anyEligible;
    private struct TransformEntry
    {
        internal int Key, Epoch;
        internal Vector3 Position, Euler, Scale;
        internal Matrix4x4 Matrix;
    }
    private TransformEntry[] transforms;
    private int transformEpoch;
    private readonly Matrix4x4[] lightTransforms = new Matrix4x4[BoundsHierarchy.LeafSize + 2];
    private readonly Color[] lightColors = new Color[BoundsHierarchy.LeafSize + 2];
    private readonly Vector4[] offsetsBySlot = new Vector4[BoundsHierarchy.LeafSize];
    private int packedCount, probes;
    private bool lastPack, packLights, mixed;
    internal BoundsHierarchy EditorTree => tree;

    internal void Replay(Camera camera, int draws)
    {
        if (draws == 0 || buffers == null || activeCamera) return;
        activeCamera = camera;
        buffers.Replay(draws);
    }

    internal bool LodEngaged { get; private set; }
    internal int LastBodiesDrawn { get; private set; }
    internal int LastDraws { get; private set; }
    internal int LastOverdrawCulled => grid.BodiesCulledByOverdraw;
    internal int LastNodesVisited { get; private set; }

    // Runtime opens the renderer before BuildPath/Apply. Leaf summaries are valid only at Rebuild.
    internal VirtualFloorRenderer(VirtualFloorStore store, int generation)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.generation = generation;
    }

    internal void Rebuild(int generation)
    {
        if (store == null) throw new ObjectDisposedException(nameof(VirtualFloorRenderer));
        Release();
        this.generation = generation;
        RefreshBounds();
        Prepare();
        if (editor == null)
        {
            VirtualTileRuntime.Pool?.Warm();
            int count = Math.Min(VirtualRenderLimits.Samples, store.Count);
            transforms = new TransformEntry[count];
            if (!staticTrack) lights.EnsureCapacity(count);
            int capacity = store.Count <= VirtualRenderLimits.Samples || store.AnimatedTrack ? count : VirtualRenderLimits.Bodies;
            bool pages = packLights && !staticTrack && (store.Count <= VirtualRenderLimits.Samples || store.AnimatedTrack) &&
                CanInstance();
            if (pages)
            {
                instances ??= new FloorInstances(FloorInstances.Buffers);
                try { instances.Reserve(); }
                catch (Exception ex)
                {
                    // Too little memory for all of them. Play starts with a few and has a fallback of its own.
                    Main.Warn($"Floor pages will grow during play: {ex.Message}");
                    instances.Dispose();
                    instances = new FloorInstances(FloorInstances.Buffers);
                }
                // Create the objects of the first pages now instead of in a frame of play.
                int leaves = (store.Count + BoundsHierarchy.LeafSize - 1) / BoundsHierarchy.LeafSize;
                for (int i = 0; i < Math.Min(leaves, instances.Pages.Length); i++)
                    buffers.Warm(instances.Pages[i]);
            }
            if (packLights && !staticTrack && CanInstance()) buffers.PrepareStrips();
            buffers.Warm(capacity, 1 + (top.Mesh == null ? 0 : 1) + (bottom.Mesh == null ? 0 : 1),
                packLights && !pages && (staticTrack || mixed && anyEligible));
            templates.BeginPass();
            WarmShapes(count, ADOBase.controller.baseFloorDimensions);
        }
    }

    internal void RefreshBounds()
    {
        replayPass = cacheValid = false;
        InvalidatePages();
        staticTrack = store.StaticTrack;
        mixed = !staticTrack && !store.SimpleBounds;
        FindFixedLeaves();
        eligible = null;
        anyEligible = true;
        if (mixed && store.Count <= VirtualRenderLimits.Samples)
        {
            eligible = new bool[(store.Count + BoundsHierarchy.LeafSize - 1) / BoundsHierarchy.LeafSize];
            anyEligible = false;
            for (int leaf = 0; leaf < eligible.Length; leaf++)
            {
                int start = leaf * BoundsHierarchy.LeafSize, end = Math.Min(start + BoundsHierarchy.LeafSize, store.Count);
                for (int i = start, run = 0; i < end; i++)
                {
                    run = store.Packable(i) ? run + 1 : 0;
                    if (run < 8) continue;
                    anyEligible = eligible[leaf] = true;
                    break;
                }
            }
        }
        if (tree == null) tree = new BoundsHierarchy(store);
        else if (store.TimeCulled)
        {
            if (store.SimpleBounds) tree.Retime(store);
            else tree = new BoundsHierarchy(store);
        }
    }

    internal void Publish(EditorView view, in EditImpact impact)
    {
        if (editor == view && store == view.Document.Store && impact.Mask == Dirty.None &&
            impact.OldCount == impact.NewCount && tree != null) return;
        editor = view;
        store = view.Document.Store;
        if (tree == null) tree = new BoundsHierarchy(view.Document);
        else if (impact.OldCount != impact.NewCount || (impact.Mask & (Dirty.Path | Dirty.Bounds | Dirty.Position | Dirty.Style)) != 0)
            tree.Refit(view.Document, Math.Max(0, impact.First - 1), Math.Min(view.Document.Count - 1, impact.End) + 1);
        if (buffers == null) Prepare();
        ResetAttempt();
    }

    private void Prepare()
    {
        templates = editor == null ? TakeWarmed() : new FloorTemplateCache();
        gc = ADOBase.gc;
        var prefab = ADOBase.lm.meshFloor;
        var floor = prefab.GetComponent<scrFloor>();
        var mesh = prefab.GetComponentInChildren<FloorMesh>(true);
        if (!mesh || !gc) throw new InvalidOperationException("Missing virtual floor prefab or textures");
        inset = mesh._useFInset2;
        hex = mesh._isHexagon;
        floorLayer = mesh.gameObject.layer;
        floorSorting = SortingLayer.NameToID("Floor");
        var glow = gc.prefab_topGlow ? gc.prefab_topGlow.GetComponent<SpriteRenderer>() : null;
        // Awake sizes the light from the prefab before SetOpacity changes dontChangeMySprite.
        top = Glow.From(glow, floor && floor.dontChangeMySprite ? .32f : 1.28f);
        bottom = Glow.From(floor ? floor.bottomGlow : null);
        packLights = bottom.Mesh == null && top.Sorting == floorSorting && top.Material &&
            top.Material.shader == Shader.Find("Sprites/Default") && top.Material.color.Equals(Color.white);
        var game = ADOBase.customLevel;
        customShadow = game && game.levelData.trackShadowColor.HasValue;
        animateSpeed = Persistence.animateSpeedChange;
        var material = game ? game.customWorldMaterial : null;
        if (!material) material = mesh.GetComponent<MeshRenderer>().sharedMaterial;
        buffers = new VirtualDrawBuffers(material) { EditorMode = editor != null };
        if (editor != null)
        {
            dimensions = ADOBase.controller.baseFloorDimensions;
            if (store.Holds.Count != 0 && ADOBase.lm.lm2 && ADOBase.lm.lm2.holdTex && gc.holdShader)
                buffers.PrepareHold();
        }
        Camera.onPostRender += EndCamera;
    }

    internal void Draw(Camera camera, double songTime, int frame, int renderPass)
    {
        if (store == null) return;
        if (buffers == null) Rebuild(generation);
        if (activeCamera && camera == activeCamera && frame == activeFrame && renderPass == activePass) return;
        if (!camera || camera.cullingMask == 0) { ResetAttempt(); return; }
        if (activeCamera) EndCamera(activeCamera);
        editor?.EndCamera();
        activeCamera = camera;
        activeFrame = frame;
        activePass = renderPass;
        var controller = ADOBase.controller;
        FloorGpuStats.Begin();
        templates.BeginPass();
        var view = camera.projectionMatrix * camera.worldToCameraMatrix;
        bool editing = editor != null;
        if (lightEpoch != store.AttemptVersion)
        {
            lights.Clear();
            instances?.Invalidate();
            lightEpoch = store.AttemptVersion;
        }
        // Simple, very large tracks still need bounded traversal at overview zoom.
        bool full = store.Count <= VirtualRenderLimits.Samples || !editing && store.AnimatedTrack;
        tree.FullDetail = buffers.FullDetail = full;
        int selected = editor?.SelectionRevision ?? 0;
        bool numbers = editing && editor.Editor.showFloorNums, comments = editing && Persistence.markFloorWithComment;
        var vfx = editing ? editor.Editor.vfxIconColor : default;
        var style = editing ? default : scrVfx.instance.tileFlashStyle;
        int hit = editing ? 0 : VirtualTileRuntime.HitRevision;
        bool trial = GCS.speedTrialMode, pure = GCS.hitMarginLimit == HitMarginLimit.PurePerfectOnly;
        int width = camera.pixelWidth, height = camera.pixelHeight, layers = camera.cullingMask;
        var size = controller.baseFloorDimensions;
        bool animation = Persistence.animateSpeedChange;
        var filter = GCS.filteredEvent;
        bool hidden = RDC.hideTaroGimmicks;
        int portal = editing ? -1 : VirtualTileRuntime.PortalId;
        int offsets = scrFloor.randomOffsets.Count;
        canReplay = editing ? editor.CanReplay : staticTrack;
        weaving = !editing && !staticTrack && packLights && style != TileFlashStyle.MoveToTopLayer &&
            (layers & (1 << floorLayer)) != 0 && CanInstance();
        // Pages of records replace the all-song StaticBody pages whenever a track animates.
        instanced = weaving && full;
        bool pack = instanced || (!full || store.Count <= (short.MaxValue - 10) / 5 - 100) &&
            (canReplay || !editing && mixed && anyEligible) && (layers & (1 << floorLayer)) != 0 &&
            (editing ? !numbers && editor.Count <= 1 : style != TileFlashStyle.MoveToTopLayer && packLights) &&
            buffers.CanPack();
        bool geometry = (!editing || lastRevision == store.Revision) && lastEpoch == templates.Epoch &&
            size.Equals(dimensions) && lastFilter == filter && lastStyle == style && lastPortal == portal &&
            lastOffsets == offsets && lastComments == comments && ((mask ^ layers) & (1 << top.Layer)) == 0;
        if (!geometry) InvalidatePages();
        // A background that joins this camera brings its own layer, which no page draws in.
        int shownLayers = 1 << floorLayer | 1 << top.Layer | 1 << bottom.Layer;
        bool paint = geometry && ((mask ^ layers) & shownLayers) == 0 && pixelWidth == width && pixelHeight == height &&
            animateSpeed == animation && lastCheckpoint == GCS.checkpointNum && lastNumbers == numbers && lastSwirl == GCS.FOOL_SWIRL &&
            lastGimmicks == hidden && lastVfx.Equals(vfx) && lastTrial == trial && lastPure == pure;
        bool compatible = paint && mask == layers && lastRevision == store.Revision && lastPack == pack;
        if (!paint) paintEpoch++;
        bool sameTick = !editing && replayPass && frame == replayFrame && lastHit == hit &&
            replaySong == songTime && replayVersion == store.FrameVersion;
        if (compatible && (cacheValid && canReplay || sameTick) && lastView.Equals(view))
        {
            if (editing) buffers.Pulse(editor, lastSelection != selected);
            else if (lastHit != hit) buffers.Hits(style, floorSorting);
            lastSelection = selected;
            lastHit = hit;
            buffers.Replay();
            LastDraws = buffers.Draws;
            LastNodesVisited = 0;
            return;
        }
        if (!sameTick || !compatible) transformEpoch++;
        cacheValid = false;
        replayPass = !editing && store.Holds.Count == 0 && full;
        replaySong = songTime;
        replayFrame = frame;
        replayVersion = store.FrameVersion;
        lastPack = pack;
        lastView = view;
        lastRevision = store.Revision;
        lastEpoch = templates.Epoch;
        mask = layers;
        pixelWidth = width;
        pixelHeight = height;
        dimensions = size;
        lastSelection = selected;
        lastFilter = filter;
        lastHit = hit;
        lastStyle = style;
        lastCheckpoint = GCS.checkpointNum;
        lastPortal = portal;
        lastSwirl = GCS.FOOL_SWIRL;
        lastOffsets = offsets;
        lastNumbers = numbers;
        lastComments = comments;
        lastGimmicks = hidden;
        lastVfx = vfx;
        lastTrial = trial;
        lastPure = pure;
        animateSpeed = animation;
        LastBodiesDrawn = LastDraws = LastNodesVisited = 0;
        LodEngaged = false;
        lightPass++;
        BeginExposure(frame);
        grid.Reset();
        buffers.Begin();
        // Reserve the light's sort slot even before a hit. Activating it must never
        // split a body run or change the compressed order of neighboring portals.
        cacheLights = !editing && staticTrack && style is not
            (TileFlashStyle.AlwaysBlack or TileFlashStyle.AlwaysOn or TileFlashStyle.MoveToTopLayer);
        if (bpm != ADOBase.conductor.bpm) paintEpoch++;
        bpm = ADOBase.conductor.bpm;
        if (editor != null) tree.Preview(editor.PreviewDelta);
        try
        {
            packedCount = 0;
            packedByLeaf.Clear();
            bool complete = instanced ? DrawInstances(view, songTime, frame) : pack && DrawPages(view, songTime);
            if (!complete)
            {
                int count = editor == null ? VirtualTileRuntime.CopyPriorityIds(tree.PriorityIds) : editor.Priorities(tree.PriorityIds);
                int focus = count > 0 ? tree.PriorityIds[0] : store.LowerBound(songTime);
                resting = false;
                if (!pack || !tree.Resume(focus, count)) tree.Begin(view, songTime, focus, count);
                else if (instanced && weaving) MarkWanted(tree.Probed, songTime, hit);
            }
            double clock = weaving ? store.ClockAt(songTime) : 0;
            if (weaving && !full) settled = store.SettledBy(clock);
            while (!complete && tree.Next(out int id, out bool priority))
            {
                if (full && Woven(id) || Packed(id) || Rests(id)) continue;
                if (!priority && !full)
                {
                    if (grid.BodiesSubmitted >= VirtualRenderLimits.Bodies ||
                        buffers.Draws >= VirtualRenderLimits.Draws - (editor == null ? 0 : 2))
                    {
                        LodEngaged = true;
                        break;
                    }
                }
                if (editor != null)
                {
                    EditorVisual visual;
                    if (editor.CanReplay) editor.Document.ReadEditor(id, filter, out visual);
                    else editor.Sample(id, out visual);
                    eventIcon = visual.EventIcon;
                    comment = comments && visual.Comment;
                    visual.Pose.Order = (100 + editor.Document.Count - id) * 5;
                    if (Visible(floorLayer)) editor.Auxiliary(visual, tree.Frustum);
                    if (visual.Floor.HoldLength >= 0 && Visible(0)) editor.Hold(visual, tree.Frustum, buffers);
                    Emit(visual.Floor, visual.Pose, priority, 0);
                }
                else if (!full && Woven(id))
                {
                    // Off screen, the usual path only samples and rejects the floor.
                    if (Near(id)) EmitFixed(id, priority, songTime, clock);
                }
                else
                {
                    FloorGpuStats.Enter(FloorGpuStats.Stage.Sample);
                    sampler(id, songTime, out var floor, out var pose);
                    FloorGpuStats.Leave(FloorGpuStats.Stage.Sample);
                    FloorGpuStats.Visited++;
                    FloorGpuStats.Sampled++;
                    if (floor.TapsNeeded > 1 || pose.FlashColor != 0) replayPass = canReplay = false;
                    Emit(floor, pose, priority, (float)songTime);
                    if (resting) NoteRest(id, pose);
                }
            }
            if (editor != null && Visible(floorLayer))
                LodEngaged |= !editor.FlushAuxiliary(buffers, floorLayer, floorSorting);
            if (weaving && !Weave())
            {
                ResetAttempt();
                Draw(camera, songTime, frame, renderPass);
                return;
            }
            FloorGpuStats.Enter(FloorGpuStats.Stage.Submit);
            buffers.Flush();
            FloorGpuStats.Leave(FloorGpuStats.Stage.Submit);
            if (editing && editor.CanReplay) buffers.Pulse(editor, true);
            else if (packedCount != 0) buffers.PageHits(style);
            LastDraws = buffers.Draws;
            LastNodesVisited = tree.NodesVisited;
            LodEngaged |= tree.LodEngaged || grid.LodEngaged;
            replayPass &= !templates.Deferred;
            cacheValid = canReplay && !templates.Deferred;
        }
        catch
        {
            ResetAttempt();
            throw;
        }
    }

    private bool Packed(int id) => Packed(id, out var page) && (page == null || !page.Slots[id - page.First].Hole);

    // The page is null for a range of the static path.
    private bool Packed(int id, out FloorPage page)
    {
        page = null;
        if (packedCount == 0 || !packedByLeaf.TryGetValue(id / BoundsHierarchy.LeafSize, out ulong span)) return false;
        for (int i = (int)(span >> 32); i < (int)(uint)span; i++)
        {
            if (id < packedRanges[i].First || id >= packedRanges[i].End) continue;
            page = packedRanges[i].Page;
            return true;
        }
        return false;
    }

    private bool DrawPages(in Matrix4x4 view, double songTime)
    {
        int focus = editor == null ? ADOBase.controller.currentSeqID : editor.PulseFocus;
        tree.Begin(view, songTime, focus);
        // Reject dense views before probing the cache, or they can evict the whole working set.
        Span<(int First, int End)> ranges = stackalloc (int, int)[StaticPages];
        int leaves = 0;
        while (tree.ProbeLeaf(out int first, out int end))
        {
            if (leaves == ranges.Length) return false;
            ranges[leaves++] = (first, end);
        }
        if (tree.LodEngaged) return false;
        probes = 0;
        bool complete = true;
        for (int i = 0; i < leaves; i++)
            complete &= (eligible == null || eligible[ranges[i].First / BoundsHierarchy.LeafSize]) &&
                DrawRange(ranges[i].First, ranges[i].End, songTime, 0);
        // A light belongs to the sorting slot two IDs earlier, even across leaf boundaries.
        // When that slot isn't in a packed leaf, submit just the two boundary lights normally.
        if (editor == null && Visible(top.Layer) && lastStyle != TileFlashStyle.AlwaysBlack)
            for (int i = 0; i < packedCount; i++)
            {
                int first = packedRanges[i].First;
                if (first == 0 || Packed(first - 2) && Packed(first - 1)) continue;
                for (int id = first; id < Math.Min(first + 2, store.Count); id++)
                {
                    VirtualTileRuntime.Sample(id, songTime, out var floor, out var pose);
                    pose.Body = false;
                    Emit(floor, pose, false, (float)songTime);
                }
            }
        return complete;
    }

    private bool DrawRange(int first, int end, double time, int depth)
    {
        // Bound sparse splits and never evict a mesh already queued in this pass.
        if (end - first < 8 || packedCount == StaticPages || probes++ >= StaticPages * 2) return false;
        if (!buffers.FindPage(first, end, out var page))
        {
            if (page == null) return false;
            bool built = BuildPage(page, time);
            buffers.FinishPage(page, built, page.Lights ? top.Texture : null);
            if (!built && templates.Deferred) { page.First = -1; return false; }
        }
        if (page.Vertices == 0)
        {
            // Leave the exception and both sorting slots that can receive its light dynamic.
            if (depth < 2 && page.Split >= first && page.Split < end)
            {
                DrawRange(first, page.Split - (page.Lights ? 2 : 0), time, depth + 1);
                DrawRange(page.Split + 1, end, time, depth + 1);
            }
            return false;
        }
        if (!tree.Frustum.Outside(page.Bounds.min, page.Bounds.max))
        {
            if (!buffers.SubmitPage(page)) return false;
            LastBodiesDrawn += end - first;
        }
        Pack(first, end, null);
        return true;
    }

    private bool BuildPage(VirtualDrawBuffers.Page page, double time)
    {
        page.Lights = editor == null && Visible(top.Layer) && lastStyle != TileFlashStyle.AlwaysBlack;
        int first = page.First, end = page.End;
        page.Split = -1;
        page.LightEnd = Math.Min(end + 2, store.Count);
        if (page.Lights)
            for (int id = end; id < page.LightEnd; id++)
            {
                if (mixed && !store.StaticBody(id)) { page.Split = end - 1; return false; }
                VirtualTileRuntime.Sample(id, time, out _, out var pose);
                RememberLight(id - first, pose, Transform(pose));
            }
        // Generate the stream forward once. Reverse sort order would otherwise seek for every tile.
        for (int id = first; id < end; id++) offsetsBySlot[id - first] = FloorTextureOffsets.Get(id);
        for (int id = end - 1; id >= first; id--)
        {
            page.Split = id;
            if (editor == null && !store.Packable(id)) return false;
            FloorSample floor;
            TilePose pose;
            if (editor == null) VirtualTileRuntime.Sample(id, time, out floor, out pose);
            else
            {
                editor.Document.ReadEditor(id, lastFilter, out var visual);
                floor = visual.Floor;
                pose = visual.Pose;
                if (visual.Comment && lastComments || floor.NumPlanets > 2 ||
                    editor.Document.CountRows(id, LevelEventType.PositionTrack, false) != 0) return false;
            }
            if (!pose.Body || pose.Icon != FloorIcon.None || floor.TapsNeeded > 1 || floor.IsPortal ||
                floor.HoldLength >= 0 || pose.TextureId >= 0 || pose.SpriteId >= 0 || pose.IconId >= 0 ||
                pose.OutlineId >= 0 || pose.Flash != 0 || pose.FlashColor != 0 || pose.SortingLayerId != 0 ||
                pose.Layer != 0 || !(pose.Opacity > 0) || pose.Scale.x == 0 || pose.Scale.y == 0 ||
                !float.IsFinite(pose.Opacity + pose.Glow + pose.Scale.x + pose.Scale.y + pose.Scale.z +
                    pose.Euler.x + pose.Euler.y + pose.Euler.z + pose.Position.x + pose.Position.y + pose.Position.z)) return false;
            Dimensions(dimensions, floor, pose.Style, out float width, out float length);
            if (!(width > 0 && length > 0) || !float.IsFinite(width + length)) return false;
            var mesh = BodyTemplate(floor, pose.Style, width, length, false);
            if (mesh == templates.Simple || !mesh.Valid) return false;
            var matrix = Transform(pose);
            comment = false;
            if (pose.Style == TrackStyle.Standard && pose.UV2Offset.Equals(Vector4.zero))
                pose.UV2Offset = offsetsBySlot[id - first];
            var paint = BodyState(floor, pose, floorLayer, (float)time);
            var offset = paint.Offset;
            paint.Offset = default;
            paint.DynamicId = 0;
            paint.Color = Color.white;
            paint.Flipped = false;
            if (id == end - 1) page.Paint = paint;
            else if (!page.Paint.SamePaint(paint)) return false;
            int slot = id - first;
            // Unity draws the sprite shader first when a light ties with the body two floors behind it.
            if (page.Lights && id + 2 < page.LightEnd && !Light(slot + 2)) return false;
            if (!buffers.Pack(mesh, matrix, pose.Color, offset, slot)) return false;
            if (page.Lights) RememberLight(slot, pose, matrix);
        }
        return !page.Lights || first > 0 || (page.LightEnd < 2 || Light(1)) && Light(0);

        void RememberLight(int slot, in TilePose pose, in Matrix4x4 transform)
        {
            lightTransforms[slot] = transform * top.Local;
            lightColors[slot] = pose.DisableGlow ? new Color(1, 1, 1, 0) : LightColor(pose.Opacity, pose.Glow);
        }

        bool Light(int slot) => lightColors[slot].a <= 0 ||
            buffers.Pack(top.Mesh, lightTransforms[slot], lightColors[slot], default, -1 - slot);
    }

    private bool Visible(int layer) => (uint)layer < 32 && (mask & (1 << layer)) != 0;

    internal bool Hit(in EditorVisual visual, in TileIntersection area, int layers)
    {
        ref readonly var p = ref visual.Pose;
        int layer = p.Layer == 0 ? floorLayer : p.Layer;
        if (!p.Body || !(p.Opacity > 0) || (uint)layer >= 32 || (layers & (1 << layer)) == 0) return false;
        Dimensions(dimensions, visual.Floor, p.Style, out float width, out float length);
        if (!(width > 0 && length > 0) || !float.IsFinite(width + length)) return false;
        var template = BodyTemplate(visual.Floor, p.Style, width, length, priority: true);
        return template != templates.Simple && template.Valid && area.Hits(template.Polygon, Transform(p));
    }

    private Template BodyTemplate(in FloorSample floor, TrackStyle style, float width, float length, bool priority) =>
        BodyTemplate(templates, floor, style, width, length, priority);

    private Template BodyTemplate(FloorTemplateCache cache, in FloorSample floor, TrackStyle style, float width, float length, bool priority)
    {
        float entry = (Mathf.PI / 2f - (float)floor.EntryAngle) % (Mathf.PI * 2f);
        float exit = (Mathf.PI / 2f - (float)floor.ExitAngle) % (Mathf.PI * 2f);
        return cache.Get((entry + 0f) * Mathf.Rad2Deg, exit * Mathf.Rad2Deg, width, length,
            floor.MidSpin ? 3 : 40, style == TrackStyle.Gems, hex, inset, priority);
    }

    private void Emit(in FloorSample floor, in TilePose pose, bool priority, float songTime)
    {
        shown = Shown.Nothing;
        if (!float.IsFinite(pose.Opacity) || pose.Scale.x == 0 || pose.Scale.y == 0 ||
            !float.IsFinite(pose.Scale.x) || !float.IsFinite(pose.Scale.y) || !float.IsFinite(pose.Scale.z) ||
            !float.IsFinite(pose.Euler.x) || !float.IsFinite(pose.Euler.y) || !float.IsFinite(pose.Euler.z)) return;
        shown = Shown.Something;
        int layer = pose.Layer == 0 ? floorLayer : pose.Layer;
        bool body = pose.Opacity > 0 && pose.Body && Visible(layer);
        bool glow = editor == null && !pose.DisableGlow && float.IsFinite(pose.Glow) &&
            lastStyle != TileFlashStyle.MoveToTopLayer;
        bool hasTop = glow && pose.Opacity > 0 && (pose.Top || cacheLights) && top.Mesh != null && Visible(top.Layer) && !LightPacked(floor.Id);
        bool hasBottom = glow && (pose.Bottom || cacheLights) && bottom.Mesh != null && Visible(bottom.Layer);
        if (!body && !hasTop && !hasBottom)
        {
            shown = Shown.Nothing;
            if (pose.Opacity <= 0 && lights.TryGetValue(floor.Id, out var fading))
            {
                if (fading.Once(lightPass)) fading.Sample(top.Initial, activeFrame, false, floor.HoldLength >= 0, pose.Opacity, pose.Glow);
                lights[floor.Id] = fading;
            }
            return;
        }

        var matrix = CachedTransform(floor.Id, pose);
        var bodyMatrix = matrix;
        var footprint = default(Rect);
        int passes = 0;
        Template template = null;
        if (body)
        {
            Dimensions(dimensions, floor, pose.Style, out float width, out float length);
            if (width > 0 && length > 0 && float.IsFinite(width) && float.IsFinite(length))
            {
                template = BodyTemplate(floor, pose.Style, width, length, priority || tree.FullDetail);
                if (template == templates.Simple || !template.Valid)
                {
                    template = templates.Simple;
                    LodEngaged = true;
                    float size = 2 * (Math.Max(width, length) + .11f);
                    bodyMatrix *= Matrix4x4.Scale(new Vector3(size, size, 1));
                }
                body = Include(template.Bounds, bodyMatrix, ref footprint, ref passes);
                if (body && !tree.FullDetail && !priority && footprint.width * pixelWidth < 1 && footprint.height * pixelHeight < 1)
                {
                    var bounds = template.Bounds;
                    bodyMatrix *= Matrix4x4.TRS(bounds.center, Quaternion.identity, bounds.size);
                    template = templates.Simple;
                    LodEngaged = true;
                }
            }
            else body = false;
        }
        Matrix4x4 topMatrix = default, bottomMatrix = default;
        if (hasTop)
        {
            topMatrix = matrix * top.Local;
            hasTop = Include(top.Mesh.Bounds, topMatrix, ref footprint, ref passes);
        }
        if (hasBottom)
        {
            bottomMatrix = matrix * bottom.Local;
            hasBottom = Include(bottom.Mesh.Bounds, bottomMatrix, ref footprint, ref passes);
        }
        Color topColor = LightColor(pose.Opacity, pose.Glow);
        if (editor == null && !staticTrack && top.Mesh != null && tree.FullDetail)
        {
            bool seen = lights.TryGetValue(floor.Id, out var light);
            if (seen || body || hasTop)
            {
                if (light.Once(lightPass)) light.Sample(top.Initial, activeFrame, body || hasTop, floor.HoldLength >= 0, pose.Opacity, pose.Glow);
                lights[floor.Id] = light;
                topColor = light.Top;
                if ((body || hasTop) && Woven(floor.Id)) Expose(floor.Id);
            }
        }
        if (passes == 0 && (template == null || template != templates.Simple))
        {
            shown = Shown.OffScreen;
            shownReach = template == null ? 0 : Reach(template.Bounds);
        }
        if (passes == 0 || !tree.FullDetail && !grid.AdmitFloor(footprint, priority, pixelWidth, pixelHeight)) return;
        if (body)
        {
            var state = BodyState(floor, pose, layer, songTime);
            if (AppendBody(template, bodyMatrix, state, floor.Id))
            {
                LastBodiesDrawn++;
                editor?.Visible(floor.Id);
            }
            else LodEngaged = true;
        }
        if (hasTop && topColor.a != 0) AddGlow(top, topMatrix, topColor, pose.Order + 10, floor.Id, pose.Top);
        if (hasBottom && bottom.Initial.a != 0) AddGlow(bottom, bottomMatrix, bottom.Initial, pose.Order - 12, floor.Id, pose.Bottom);
    }

    internal static void Dimensions(Vector2 size, in FloorSample f, TrackStyle style, out float width, out float length)
    {
        if (style is TrackStyle.Basic or TrackStyle.Minimal or TrackStyle.Neon or TrackStyle.NeonLight)
        {
            length = (size.x + .03f) * f.LengthMult;
            width = (size.y + .0375f) * f.WidthMult;
            if (style == TrackStyle.Minimal && f.LengthMult != 0)
                length = (length / f.LengthMult - .03f) * f.LengthMult;
        }
        else
        {
            length = size.x * f.LengthMult;
            width = size.y * f.WidthMult;
        }
    }

    private Matrix4x4 CachedTransform(int id, in TilePose p)
    {
        if (transforms == null || !replayPass) return Transform(p);
        ref var entry = ref transforms[id % transforms.Length];
        if (entry.Key == id + 1 && entry.Epoch == transformEpoch && entry.Position.Equals(p.Position) &&
            entry.Euler.Equals(p.Euler) && entry.Scale.Equals(p.Scale)) return entry.Matrix;
        entry.Key = id + 1;
        entry.Epoch = transformEpoch;
        entry.Position = p.Position;
        entry.Euler = p.Euler;
        entry.Scale = p.Scale;
        return entry.Matrix = Transform(p);
    }

    private static Matrix4x4 Transform(in TilePose p)
    {
        if (p.Euler.x != 0 || p.Euler.y != 0) return Matrix4x4.TRS(p.Position, Quaternion.Euler(p.Euler), p.Scale);
        float a = p.Euler.z * Mathf.Deg2Rad;
        // Most tiles are not turned.
        float c = 1, s = a;
        if (a != 0) { c = Mathf.Cos(a); s = Mathf.Sin(a); }
        return new Matrix4x4
        {
            m00 = c * p.Scale.x, m01 = -s * p.Scale.y, m03 = p.Position.x,
            m10 = s * p.Scale.x, m11 = c * p.Scale.y, m13 = p.Position.y,
            m22 = p.Scale.z, m23 = p.Position.z, m33 = 1
        };
    }

    private bool Include(in Bounds local, in Matrix4x4 m, ref Rect rect, ref int passes)
    {
        if (!Box(local, m, out var c, out var r) || !tree.Frustum.Project(in c, in r, out var part)) return false;
        rect = passes++ == 0 ? part : Rect.MinMaxRect(Math.Min(rect.xMin, part.xMin), Math.Min(rect.yMin, part.yMin),
            Math.Max(rect.xMax, part.xMax), Math.Max(rect.yMax, part.yMax));
        return true;
    }

    private static bool Box(in Bounds local, in Matrix4x4 m, out Vector3 c, out Vector3 r)
    {
        var lc = local.center;
        c.x = m.m00 * lc.x + m.m01 * lc.y + m.m02 * lc.z + m.m03;
        c.y = m.m10 * lc.x + m.m11 * lc.y + m.m12 * lc.z + m.m13;
        c.z = m.m20 * lc.x + m.m21 * lc.y + m.m22 * lc.z + m.m23;
        var e = local.extents;
        r.x = Abs(m.m00) * e.x + Abs(m.m01) * e.y;
        r.y = Abs(m.m10) * e.x + Abs(m.m11) * e.y;
        r.z = Abs(m.m20) * e.x + Abs(m.m21) * e.y;
        return float.IsFinite(c.x) && float.IsFinite(c.y) && float.IsFinite(c.z) && float.IsFinite(r.x + r.y + r.z);
    }

    private void AddGlow(in Glow g, in Matrix4x4 matrix, Color color, int order, int id, bool lit)
    {
        // A light shares the order of the body two floors behind it. Unity must not have to choose between them.
        if (Woven(Math.Max(0, id - 2)) && order == Expected(id) + 10)
        {
            if (!AppendLight(matrix, color, order)) LodEngaged = true;
            return;
        }
        var state = new State { Glow = true, Main = g.Texture, Color = color, Order = order,
            Layer = g.Layer, SortingLayer = g.Sorting, SpriteMaterial = g.Material,
            DynamicId = cacheLights ? id + 1 : 0, Hidden = !lit };
        if (!buffers.Append(g.Mesh, matrix, state)) LodEngaged = true;
    }

    private State BodyState(in FloorSample floor, in TilePose p, int layer, float songTime)
    {
        BodyPaint(floor, p, layer, songTime, null, 0, out var s);
        return s;
    }

    // A page keeps each floor's random UV offset. Seeking that stream for a single floor is slow.
    // The large struct is filled in place. An object initializer and a return value copy it twice.
    private void BodyPaint(in FloorSample floor, in TilePose p, int layer, float songTime, FloorPage page, int slot, out State s)
    {
        var custom = p.TextureId >= 0 ? VirtualTileRuntime.Texture(p.TextureId) : null;
        var sprite = p.SpriteId >= 0 ? VirtualTileRuntime.Sprite(p.SpriteId) : null;
        bool standard = p.Style == TrackStyle.Standard, gems = p.Style == TrackStyle.Gems;
        if (p.TextureId >= 0 || p.SpriteId >= 0 || p.IconId >= 0 || p.OutlineId >= 0) canReplay = false;
        s = default;
        s.Layer = layer;
        s.SortingLayer = p.SortingLayerId == 0 ? floorSorting : p.SortingLayerId;
        s.Order = p.Order;
        s.Tile = sprite ? sprite.texture : gems ? gc.tex_gem : custom ? custom : standard ? gc.tex_floorTileDefault : gc.tex_floorTileNone;
        s.Perlin = standard ? gc.tex_perlinDefault : gc.tex_perlinNone;
        s.Scale = custom ? p.TextureScale : 10;
        s.Tune = 1;
        s.Sprite = gems || sprite;
        s.Color = p.Color;
        s.Alpha = p.Opacity;
        s.Flash = p.Flash;
        s.FlashColor = p.FlashColor;
        s.Offset = p.UV2Offset;
        s.Comment = comment ? new Color(131f / 255f, 0, 1, .46f) : Color.clear;
        s.DynamicId = editor != null || lastStyle == TileFlashStyle.MoveToTopLayer ? floor.Id + 1 : 0;
        s.IconColor = p.IconColor;
        s.Angle = p.IconAngle;
        s.Flipped = p.FlipIcon;
        s.IconScale = p.IconScale;
        if (editor == null && (floor.IsPortal || p.CustomIcon && p.Icon == FloorIcon.Portal))
            s.Portal = VirtualTileRuntime.Pool.Slots[floor.Id];
        if (editor == null && floor.HoldLength >= 0 && VirtualTileRuntime.Pool.Slots[floor.Id] is { } resident)
            s.HoldRenderer = resident.holdRenderer;
        if ((standard || custom) && !s.Sprite && s.Offset.Equals(Vector4.zero))
            s.Offset = page == null ? FloorTextureOffsets.Get(floor.Id) : page.Slots[slot].Uv;
        switch (p.Style)
        {
            case TrackStyle.Basic: s.Main = gc.tex_floorEdgeBasic; break;
            case TrackStyle.Minimal: s.Main = gc.tex_floorEdgeMinimal; break;
            case TrackStyle.Neon:
            case TrackStyle.NeonLight:
                s.Main = p.Style == TrackStyle.NeonLight ? gc.tex_floorEdgeNeonLight :
                    floor.TapsNeeded == 2 ? gc.tex_floorEdgeNeon2 : gc.tex_floorEdgeNeon;
                s.Shadow = new Color(1, 1, 1, .35f);
                break;
            default:
                s.Main = gc.tex_floorEdgeDefault;
                s.Shadow = new Color(0, 0, 0, .45f);
                s.Tune = 1.23f;
                break;
        }
        if (customShadow || !p.Shadow.Equals(Color.black)) s.Shadow = p.Shadow;
        Icon(floor, p, songTime, ref s);
    }

    internal static Sprite VfxSprite(LevelEventType type, Sprite fallback,
        System.Collections.Generic.IDictionary<LevelEventType, Sprite> icons, ref float scale)
    {
        if (type == LevelEventType.None || icons == null || !icons.TryGetValue(type, out var sprite) ||
            ReferenceEquals(sprite, null)) return fallback;
        scale = .6f;
        return sprite;
    }

    // An old chart turns a finished sprite instead of building a mesh, and its icon turns along.
    // Swirls make up for that, and so do hold arrows on long tiles.
    internal static float SpriteTurn(FloorIcon icon, float angle, double entry, double exit, bool wide)
    {
        if (icon == FloorIcon.Swirl) return angle;
        if (icon is FloorIcon.HoldArrowShort or FloorIcon.HoldArrowLong) return wide ? angle : angle + Mathf.PI;
        double start = scrMisc.mod((float)(exit - entry), 6.2831854820251465) <= 3.1415927410125732 ? entry : exit;
        return (float)(start + (wide ? Math.PI / 2 : -Math.PI / 2));
    }

    // Whether a tile with a checkpoint shows it instead of its other icon: from the moment play lands on it. A level that
    // starts from a checkpoint also shows the earlier ones, but the editor leaves the tiles up to its start alone.
    // Practice marks no new ones, but starting from a checkpoint still shows those up to it.
    internal static bool Reached(int id, bool passed, int start, bool editing, bool practice, int checkpoint) =>
        practice ? !editing && checkpoint != 0 && id <= checkpoint : passed && (!editing || id > start);

    // The game chooses icons when Play starts, so a pause during play changes none of them.
    private void Icon(in FloorSample f, in TilePose p, float time, ref State s)
    {
        Sprite icon = null, outline = null;
        var kind = p.Icon;
        if (editor == null && f.Checkpoint && kind != FloorIcon.Portal && !GCS.speedTrialMode &&
            GCS.hitMarginLimit != HitMarginLimit.PurePerfectOnly &&
            Reached(f.Id, p.GraySpeed, ADOBase.controller.playerOne.marginTracker.startSeqID, ADOBase.isLevelEditor,
                GCS.practiceMode, GCS.checkpointNum)) kind = FloorIcon.Checkpoint;
        switch (kind)
        {
            case FloorIcon.Portal: icon = gc.sprPortal; break;
            case FloorIcon.Swirl:
            case FloorIcon.SwirlCW:
                icon = p.RedSwirl ? gc.sprIconSwirlRed : gc.sprIconSwirlBlue;
                outline = gc.sprOutlineSwirl;
                break;
            case FloorIcon.Checkpoint:
                if (!GCS.speedTrialMode && (editor != null || GCS.hitMarginLimit != HitMarginLimit.PurePerfectOnly))
                {
                    icon = GCS.checkpointNum >= f.Id + f.CheckpointOffset ? gc.sprIconCheckpointLit : gc.sprIconCheckpoint;
                    outline = gc.sprOutlineCheckpoint;
                }
                break;
            case FloorIcon.MultiPlanetTwo: icon = gc.sprIconMultiPlanetTwo; outline = gc.sprOutlineMultiPlanetTwo; break;
            case FloorIcon.MultiPlanetThreeMore: icon = gc.sprIconMultiPlanetThreeMore; outline = gc.sprOutlineMultiPlanetThreeMore; break;
            case FloorIcon.MultiPlanetThreeLess: icon = gc.sprIconMultiPlanetThreeLess; outline = gc.sprOutlineMultiPlanetThreeLess; break;
            case FloorIcon.HoldArrowLong: icon = gc.sprIconHoldArrowLong; outline = gc.sprOutlineHoldArrowLong; break;
            case FloorIcon.HoldArrowShort: icon = gc.sprIconHoldArrowShort; outline = gc.sprOutlineHoldArrowShort; break;
            case FloorIcon.HoldReleaseLong: icon = gc.sprIconHoldReleaseLong; outline = gc.sprOutlineHoldReleaseLong; break;
            case FloorIcon.HoldReleaseShort: icon = gc.sprIconHoldReleaseShort; outline = gc.sprOutlineHoldReleaseShort; break;
            case FloorIcon.SameSpeed when editor != null: icon = gc.sprIconSameSpeed; outline = gc.sprOutlineSameSpeed; break;
            case FloorIcon.OneVfx when editor != null: icon = gc.sprIconVfx; break;
            case FloorIcon.Vfx when editor != null:
                icon = VfxSprite(eventIcon, gc.sprIconVfx, GCS.levelEventIcons, ref s.IconScale);
                s.IconColor = editor.Editor.vfxIconColor;
                s.Angle = 0;
                break;
            case FloorIcon.Rabbit: case FloorIcon.AnimatedRabbit:
            case FloorIcon.DoubleRabbit: case FloorIcon.AnimatedDoubleRabbit:
            case FloorIcon.Snail: case FloorIcon.AnimatedSnail:
            case FloorIcon.DoubleSnail: case FloorIcon.AnimatedDoubleSnail:
                bool rabbit = kind is FloorIcon.Rabbit or FloorIcon.DoubleRabbit or FloorIcon.AnimatedRabbit or FloorIcon.AnimatedDoubleRabbit;
                bool twice = kind is FloorIcon.DoubleRabbit or FloorIcon.AnimatedDoubleRabbit or FloorIcon.DoubleSnail or FloorIcon.AnimatedDoubleSnail;
                var frames = rabbit ? gc.rabbitSpritesArr : gc.snailSpritesArr;
                if (editor == null && (animateSpeed || kind >= FloorIcon.AnimatedSnail) && frames != null && frames.Length >= (twice ? 10 : 5))
                {
                    if (!p.GraySpeed) canReplay = false;
                    float beat = 60f / (bpm * f.Speed);
                    int index = twice ? 5 : 0;
                    if (!p.GraySpeed)
                    {
                        tickBeat = beat;
                        index += Phase(time, beat) ? 3 : 1;
                    }
                    icon = frames[index];
                    if (!p.GraySpeed) outline = frames[index + 1];
                }
                else if (rabbit)
                {
                    icon = twice ? gc.sprIconDoubleRabbit : gc.sprIconRabbit;
                    outline = twice ? gc.sprOutlineDoubleRabbit : gc.sprOutlineRabbit;
                }
                else
                {
                    icon = twice ? gc.sprIconDoubleSnail : gc.sprIconSnail;
                    outline = twice ? gc.sprOutlineDoubleSnail : gc.sprOutlineSnail;
                }
                break;
        }
        bool swirl = kind == FloorIcon.Swirl;
        if (kind != p.Icon) s.Flipped = false;
        if (p.IconAngle == 0 && (swirl || kind is FloorIcon.HoldArrowShort or FloorIcon.HoldArrowLong))
        {
            float arc = (float)scrMisc.GetAngleMoved((float)f.EntryAngle, (float)f.ExitAngle, !f.CCW);
            if (swirl && Math.Abs(arc) <= 1e-6f && !f.MidSpin) arc = Mathf.PI * 2;
            if (swirl)
            {
                icon = arc < 3.1415918f ? gc.sprIconSwirlRed : gc.sprIconSwirlBlue;
                s.Flipped = f.CCW;
            }
            float angle = -(float)f.EntryAngle + Mathf.PI / 2 - (swirl ? arc / 2 : arc) * (f.CCW ? -1 : 1);
            s.Angle = -(swirl ? angle - Mathf.PI / 2 : angle);
        }
        if (store.LegacyPath != null) s.Angle = SpriteTurn(kind, s.Angle, f.EntryAngle, f.ExitAngle, ADOBase.controller.tileShape == TileShape.Long);
        if (p.IconId >= 0) icon = VirtualTileRuntime.Sprite(p.IconId);
        if (p.OutlineId >= 0) outline = VirtualTileRuntime.Sprite(p.OutlineId);
        if (!p.Outline) outline = null;
        s.Icon = icon ? icon.texture : gc.tex_clear;
        s.Outline = outline ? outline.texture : gc.tex_clear;
        // Every read of a sprite's texture is a native call.
        if (outline) s.IconScale *= (float)s.Outline.width / outline.pixelsPerUnit;
        else if (icon) s.IconScale *= (float)s.Icon.width / icon.pixelsPerUnit;
        if (editor == null) s.IconColor.a *= p.Opacity;
    }

    private void EndCamera(Camera camera)
    {
        if (camera != activeCamera) return;
        buffers.Reset();
        editor?.EndCamera();
        activeCamera = null;
    }

    internal void ResetAttempt()
    {
        activeCamera = null;
        resting = false;
        Array.Clear(rests, 0, rests.Length);
        lights.Clear();
        buffers?.Reset();
        packedCount = 0;
        InvalidatePages();
        cacheLights = false;
        replayPass = cacheValid = false;
        LastBodiesDrawn = LastDraws = LastNodesVisited = 0;
        LodEngaged = false;
        grid.Reset();
    }

    private void InvalidatePages()
    {
        buffers?.InvalidatePages();
        if (instances == null) return;
        foreach (var page in instances.Pages) if (page.Ready) Retire(page);
        instances.Invalidate();
    }

    private void Release()
    {
        Camera.onPostRender -= EndCamera;
        ResetAttempt();
        instances?.Dispose();
        instances = null;
        instancing = true;
        buffers?.Dispose();
        buffers = null;
        tree = null;
        KeepWarmed();
        templates = null;
        gc = null;
        top = bottom = default;
    }

    public void Dispose()
    {
        Release();
        editor = null;
        store = null;
    }
}
