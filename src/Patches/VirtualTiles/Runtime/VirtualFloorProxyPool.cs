using System;
using System.Collections.Generic;
using DG.Tweening;
using UnityEngine;
using Object = UnityEngine.Object;
using static Potato.VirtualTileRuntime;

namespace Potato;

internal sealed class VirtualFloorProxyPool
{
    internal const int AnchorLimit = 512, RootLimit = 256, UiLimit = 32;
    // Each hold on screen also needs the floors around it. The rest is room for floors that are read outside the window.
    internal const int HoldLimit = 256, WindowLimit = RootLimit + 3 * HoldLimit, ResidentLimit = WindowLimit + RootLimit;
    internal readonly List<scrFloor> Slots;
    internal readonly List<scrFloor> Residents = new(RootLimit + AnchorLimit);
    private readonly Dictionary<int, int> leases = new(RootLimit + AnchorLimit);
    private readonly Dictionary<int, int> ui = new(UiLimit);
    private readonly HashSet<int> anchors = new(AnchorLimit), wanted = new(RootLimit);
    private readonly Stack<scrFloor> spare = new(RootLimit + AnchorLimit);
    private readonly Stack<scrFloor> reassign = new(RootLimit + AnchorLimit);
    private readonly GameObject root = new("Virtual floors");
    private readonly GameObject prefab;
    private readonly List<scrFloor> pending = new(RootLimit);
    private readonly List<Renderer> renderers = new(16);
    private readonly List<Collider2D> colliders = new(8);
    private int prefabChildren, movableXor;
    private int slideFrom = -1;
    private readonly int[] lastWindow = new int[WindowLimit];
    private int windowCount = -1;
    private bool regroup, staticTrack;
    internal bool HoldsChanged;
    private int decorationId = -1, decorationRevision, decorationFrame;
    private bool decorationEditor;
    private double decorationTime;
    private TilePose decorationPose;

    internal VirtualFloorProxyPool(int count, scrLevelMaker maker)
    {
        Slots = new List<scrFloor>(count);
        Resize(count);
        prefab = maker.meshFloor;
        root.transform.SetParent(maker.transform, false);
    }

    internal void Show(bool show) => root.SetActive(show);

    internal void Resize(int count)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == Slots.Count) return;
        if (Slots.Capacity < count) Slots.Capacity = Math.Max(count, Slots.Capacity + 4096);
        ResetGeneration();
        if (count < Slots.Count) Slots.RemoveRange(count, Slots.Count - count);
        while (Slots.Count < count) Slots.Add(null);
    }

    private static readonly int[] startFloors = { 0, 1 };

    internal void ResetGeneration(bool returning = false)
    {
        decorationId = -1;
        anchors.Clear();
        regroup = true;
        ui?.Clear();
        leases.Clear();
        pending.Clear();
        // Drop even floors 0/1: either can own portal particles or a planet from Play.
        Window(startFloors, 0);
        if (returning) Window(startFloors, Math.Min(2, Slots.Count));
    }

    internal scrFloor PinUi(int id)
    {
        if (!ui.TryGetValue(id, out int n) && ui.Count == UiLimit)
            throw new InvalidOperationException("Editor pin limit (32)");
        var f = Pin(id);
        ui[id] = n + 1;
        return f;
    }

    internal void ReleaseUi(scrFloor f)
    {
        if (!Owns(f) || !ui.TryGetValue(f.seqID, out int n)) return;
        if (n == 1) ui.Remove(f.seqID);
        else ui[f.seqID] = n - 1;
        Release(f);
    }

    // Floors that were read since the last window and that it did not ask for.
    internal int Extra => Residents.Count - anchors.Count - wanted.Count;

    internal bool Owns(scrFloor floor) => !ReferenceEquals(floor, null) && (uint)floor.seqID < Slots.Count &&
        ReferenceEquals(Slots[floor.seqID], floor);

    private scrFloor Rent(int id)
    {
        if (Slots[id] is scrFloor resident) return resident;
        windowCount = slideFrom = -1;
        if (Residents.Count - anchors.Count >= ResidentLimit && !anchors.Contains(id))
            throw new InvalidOperationException("Virtual floor leases exhausted");
        bool active = reassign.Count != 0;
        var floor = active ? reassign.Pop() : spare.Count != 0 ? spare.Pop() : Create();
        floor.seqID = id;
        Slots[id] = floor;
        Residents.Add(floor);
        movableXor ^= id;
        if (!active && !floor.gameObject.activeSelf) floor.gameObject.SetActive(true);
        Restore(floor);
        Refresh(id);
        pending.Add(floor);
        return floor;
    }

    // Event hosts, portals and grids have already rented their permanent anchors at Rebuild.
    internal void Warm()
    {
        int target = Math.Min(Slots.Count, anchors.Count + RootLimit);
        while (Residents.Count + spare.Count + reassign.Count < target)
        {
            var floor = Create();
            floor.gameObject.SetActive(false);
            spare.Push(floor);
        }
    }

    private scrFloor Create()
    {
        var floor = Object.Instantiate(prefab, root.transform).GetComponent<scrFloor>();
        if (!floor.gameObject.activeSelf) floor.gameObject.SetActive(true);
        if (!floor.changeTrack) floor.changeTrack = floor.gameObject.AddComponent<ffxChangeTrack>();
        floor.enabled = false;
        // Include disabled prefab children. Only separately attached gameplay effects may draw.
        floor.GetComponentsInChildren(true, renderers);
        foreach (var renderer in renderers)
        {
            renderer.enabled = false;
            renderer.forceRenderingOff = true;
        }
        floor.GetComponentsInChildren(true, colliders);
        foreach (var collider in colliders) collider.enabled = false;
        if (floor.TryGetComponent<Collider2D>(out var collider2D)) floor.coll = collider2D;
        prefabChildren = floor.thisTransform.childCount;
        ADOBase.conductor.onBeats.Remove(floor);
        return floor;
    }

    private void Link()
    {
        foreach (var floor in pending)
        {
            int i = floor.seqID;
            floor.prevfloor = Slots[Math.Max(0, i - 1)];
            floor.nextfloor = i + 1 < Slots.Count ? Slots[i + 1] : null;
            if (floor.holdLength >= 0 || floor.prevfloor?.holdLength >= 0 || floor.nextfloor?.holdLength >= 0)
                HoldsChanged = true;
            if (i != 0 && floor.prevfloor is not null) floor.prevfloor.nextfloor = floor;
            if (floor.nextfloor is not null) floor.nextfloor.prevfloor = floor;
        }
        pending.Clear();
    }

    internal scrFloor Pin(int id)
    {
        var f = Rent(id);
        leases.TryGetValue(id, out var count);
        leases[id] = count + 1;
        if (pending.Count != 0) Link();
        return f;
    }

    internal void Release(scrFloor floor)
    {
        if (!Owns(floor) || !leases.TryGetValue(floor.seqID, out int count)) return;
        if (count > 1) leases[floor.seqID] = count - 1;
        else leases.Remove(floor.seqID);
    }

    internal scrFloor Anchor(int id)
    {
        // Priorities always includes floor zero for the entire attempt. The initial
        // level camera can use it without consuming a special anchor slot.
        if (id == 0 && Slots[0] is scrFloor first) return first;
        if (anchors.Count >= AnchorLimit && !anchors.Contains(id)) throw new InvalidOperationException("Too many effect anchors");
        bool added = anchors.Add(id);
        if (added) windowCount = -1;
        regroup |= added;
        try
        {
            bool promote = added && (uint)id < Slots.Count && Slots[id] is not null;
            var f = Rent(id);
            if (promote) Refresh(id);
            Link();
            return f;
        }
        catch
        {
            if (added) anchors.Remove(id);
            throw;
        }
    }

    // During ordinary play the only moving range is [focus-3, focus+9].
    // Any other window request, extra rental or change of anchor invalidates the slide.
    internal bool Slide(int focus)
    {
        if (slideFrom < 0 || focus <= slideFrom || focus - slideFrom > 12 || regroup || leases.Count != 0) return false;
        windowCount = -1;
        while (slideFrom < focus)
        {
            int leaving = slideFrom - 3, entering = slideFrom + 10;
            if (anchors.Contains(leaving) || Slots[entering] is not null || Slots[leaving] is not scrFloor floor ||
                Retire(floor)) return false;
            Rebind(floor, entering);
            slideFrom++;
        }
        return true;
    }

    internal void GameplayWindow(int[] ids, int count, int slide)
    {
        if (leases.Count == 0 && windowCount == count && slideFrom == slide && !HoldsChanged)
        {
            int i = 0;
            while (i < count && lastWindow[i] == ids[i]) i++;
            if (i == count) return;
        }
        Window(ids, count);
        if (leases.Count != 0) return;
        slideFrom = slide;
        if (count <= lastWindow.Length)
        {
            Array.Copy(ids, lastWindow, count);
            windowCount = count;
        }
    }

    internal void Window(int[] ids, int count)
    {
        windowCount = slideFrom = -1;
        if ((uint)count > ids.Length) throw new ArgumentOutOfRangeException(nameof(count));
        wanted.Clear();
        int missing = 0, firstMissing = count, requestedXor = 0;
        for (int i = 0; i < count; i++)
        {
            int id = ids[i];
            if ((uint)id >= Slots.Count) throw new ArgumentOutOfRangeException(nameof(ids));
            if (anchors.Contains(id) || !wanted.Add(id)) continue;
            requestedXor ^= id;
            if (Slots[id] is null)
            {
                if (missing++ == 0) firstMissing = i;
            }
        }
        foreach (var id in leases.Keys)
            if (!anchors.Contains(id) && wanted.Add(id)) requestedXor ^= id;
        if (wanted.Count > ResidentLimit) throw new InvalidOperationException("Virtual floor window exhausted");
        if (missing == 0 && Residents.Count == wanted.Count + anchors.Count) return;
        // Partition once per anchor change. An ordinary slide never walks the effect anchors.
        if (regroup)
        {
            int prefix = 0;
            movableXor = 0;
            for (int i = 0; i < Residents.Count; i++)
            {
                int id = Residents[i].seqID;
                if (!anchors.Contains(id)) { movableXor ^= id; continue; }
                (Residents[prefix], Residents[i]) = (Residents[i], Residents[prefix]);
                prefix++;
            }
            regroup = false;
        }
        int evictions = Residents.Count - anchors.Count - wanted.Count + missing;
        if (missing == 1 && evictions == 1)
        {
            // Exactly one ID enters and one leaves. The shared IDs cancel, including leases.
            int entering = ids[firstMissing];
            int leaving = movableXor ^ requestedXor ^ entering;
            var floor = Slots[leaving];
            System.Diagnostics.Debug.Assert(!wanted.Contains(leaving) && !anchors.Contains(leaving));
            if (!Retire(floor))
            {
                Rebind(floor, entering);
                return;
            }
        }
        for (int i = Residents.Count - 1; evictions > 0 && i >= anchors.Count; i--)
        {
            var f = Residents[i];
            int id = f.seqID;
            if (wanted.Contains(id)) continue;
            evictions--;
            movableXor ^= id;
            Unlink(f);
            int tail = Residents.Count - 1;
            Residents[i] = Residents[tail];
            Residents.RemoveAt(tail);
            if (Recycle(f, missing > 0)) missing--;
        }
        for (int i = firstMissing; i < count; i++)
            if (Slots[ids[i]] is null) Rent(ids[i]);
        Link();
    }

    private void Rebind(scrFloor floor, int entering)
    {
        movableXor ^= floor.seqID ^ entering;
        Unlink(floor);
        ResetFloor(floor, true);
        Slots[entering] = floor;
        floor.seqID = entering;
        Restore(floor);
        Refresh(entering);
        pending.Add(floor);
        Link();
    }

    private void Unlink(scrFloor f)
    {
        Capture(f);
        Slots[f.seqID] = null;
        if (f.prevfloor?.holdLength >= 0 || f.nextfloor?.holdLength >= 0) HoldsChanged = true;
        if (ReferenceEquals(f.prevfloor?.nextfloor, f)) f.prevfloor.nextfloor = null;
        if (ReferenceEquals(f.nextfloor?.prevfloor, f)) f.nextfloor.prevfloor = null;
        f.nextfloor = f.prevfloor = null;
    }

    internal void Refresh(int id)
    {
        var f = Slots[id];
        if (!f) return;
        Sample(id, Ready ? TimeNow : 0, out var s, out var p);
        f.entryTime = s.EntryTime;
        f.entryTimePitchAdj = s.EntryTimePitchAdj;
        f.entryBeat = s.EntryBeat;
        f.entryangle = s.EntryAngle;
        f.exitangle = s.ExitAngle;
        f.angleLength = s.AngleLength;
        f.speed = s.Speed;
        f.numPlanets = s.NumPlanets;
        f.isCCW = s.CCW;
        f.isSwirl = s.Swirl;
        f.turnaround = s.Turnaround;
        f.midSpin = s.MidSpin;
        f.marginScale = s.MarginScale;
        f.auto = s.Auto;
        f.showStatusText = s.ShowStatus;
        f.shouldBeAutoPlayed = s.ShouldBeAutoPlayed;
        f.isSafe = s.Safe;
        f.isLandable = s.Landable;
        f.unstable = s.Unstable;
        f.isWarning = s.Warning;
        f.hideJudgment = s.HideJudgment;
        f.hideIcon = s.HideIcon;
        f.hasConditionalChange = s.ConditionalChange;
        f.isportal = s.IsPortal;
        f.levelnumber = s.Destination;
        f.arguments = s.Arguments;
        f.countdownTicks = s.CountdownTicks;
        f.extraBeats = s.ExtraBeats;
        f.angleCorrectionType = s.AngleCorrection;
        f.planetEase = s.PlanetEase;
        f.planetEaseParts = s.EaseParts;
        f.planetEasePartBehavior = s.EaseBehavior;
        f.rotatecamera = s.RotateCamera;
        f.holdLength = s.HoldLength;
        f.holdDistance = s.HoldDistance;
        f.showHoldTiming = s.ShowHoldTiming;
        f.tapsNeeded = s.TapsNeeded;
        if (f.tapsSoFar > 0) { Store.Read(id, out var value); f.tapsNeeded = value.TapsNeeded; }
        f.freeroam = s.FreeRoam;
        f.freeroamRegion = s.Region;
        f.freeroamOffset = s.FreeOffset;
        f.freeroamDimensions = s.FreeDimensions;
        f.freeroamEndEarlyBeats = s.EndEarlyBeats;
        f.freeroamEndEase = s.EndEase;
        f.moveCamAtFreeroamEnd = s.MoveCamAtEnd;
        f.freeroamSoundOnBeat = s.FreeOnBeat;
        f.freeroamSoundOffBeat = s.FreeOffBeat;
        f.radiusScale = s.RadiusScale;
        f.widthMult = s.WidthMult;
        f.lengthMult = s.LengthMult;
        f.floatDirection = s.Direction;
        f.stringDirection = s.LegacyDirection;
        f.startPos = s.StartPos;
        f.startRot = s.StartRot;
        f.startScale = s.StartScale;
        f.offsetPos = s.OffsetPos;
        f.stickToFloor = s.Stick;
        f.initialTrackStyle = p.Style;
        f.floorIcon = p.Icon;
        f.eventIcon = Store.EventIcon(id);
        f.usedCustomFloorIcon = p.CustomIcon;
        f.opacityVal = p.Opacity;
        Pose(f, in p, true);
    }

    // Holds, grid cells and planet lines read these otherwise invisible renderers.
    internal bool NeedsVisuals(scrFloor f) => VirtualModCompat.NeedsRenderers || f.seqID == 0 ||
        anchors.Count != 0 && anchors.Contains(f.seqID) ||
        f.holdLength >= 0 || f.freeroam || f.checkIsPortal || f.tapsNeeded > 1 || f.dummyPlanets.Count != 0;

    private static bool NeedsVisuals(scrFloor f, bool anchored) => VirtualModCompat.NeedsRenderers || anchored || f.seqID == 0 ||
        f.holdLength >= 0 || f.freeroam || f.checkIsPortal || f.tapsNeeded > 1 || f.dummyPlanets.Count != 0;

    private void Pose(scrFloor f, in TilePose p, bool refresh = false, bool? anchored = null)
    {
        var t = f.thisTransform;
        if (!t.position.Equals(p.Position)) t.position = p.Position;
        if (refresh || !f.tweenRot.Equals(p.Euler)) t.eulerAngles = f.tweenRot = p.Euler;
        if (!t.localScale.Equals(p.Scale)) t.localScale = p.Scale;
        f.styleNum = (int)p.Style;
        f.dontChangeMySprite = p.DontChangeSprite;
        var tex = p.TextureId < 0 ? null : Texture(p.TextureId) as Texture2D;
        if (!ReferenceEquals(f.customTexture, tex)) f.customTexture = tex;
        f.customTextureScale = p.TextureScale;
        f.redSwirl = p.RedSwirl;
        f.graySetSpeedIcon = p.GraySpeed;
        f.disableGlow = p.DisableGlow;
        f.extendAnim = p.Extend;
        if (f.opacity != p.Opacity && f.dummyPlanets.Count != 0 &&
            (!f.multiplanetLine || ADOBase.controller.currentSeqID < f.seqID))
        {
            if (f.multiplanetLine)
            {
                f.multiplanetLine.startColor = f.multiplanetLine.startColor.WithAlpha(p.Opacity * .5f);
                f.multiplanetLine.endColor = f.multiplanetLine.endColor.WithAlpha(p.Opacity * .5f);
            }
            foreach (var dummy in f.dummyPlanets)
            {
                if (!dummy || dummy.sprite == null) continue;
                var color = dummy.sprite.color.WithAlpha(p.Opacity);
                dummy.SetPlanetColor(color);
                if (f.multiplanetLine) dummy.SetTailColor(color);
            }
        }
        bool alphaChanged = refresh || f.opacity != p.Opacity;
        f.opacity = p.Opacity;
        f.glowMultiplier = p.Glow;
        if (!(anchored.HasValue ? NeedsVisuals(f, anchored.Value) : NeedsVisuals(f))) return;
        if (refresh || f.floorRenderer.sortingOrder != p.Order) f.SetSortingOrder(p.Order);
        if (alphaChanged)
            f.floorRenderer.material.SetFloat(scrFloor.ShaderProperty_Alpha, p.Opacity);
        if (refresh || !f.floorRenderer.cachedColor.Equals(p.Color)) f.floorRenderer.color = p.Color;
        if (!f.topGlow.color.Equals(p.TopGlow)) f.topGlow.color = p.TopGlow;
        if (f.bottomGlow && !f.bottomGlow.color.Equals(p.BottomGlow)) f.bottomGlow.color = p.BottomGlow;
    }

    internal void RefreshAll()
    {
        decorationId = -1;
        staticTrack = Store.StaticTrack;
        foreach (var f in Residents) Refresh(f.seqID);
    }

    private PoseStamp posed;
    private VirtualFloorStore posedStore;
    private int audit;

    internal void UpdatePoses(double time)
    {
        decorationId = -1;
        // Refresh gives a new resident its whole pose, so only tiles that moved since the last call need another one.
        var store = Store;
        bool known = ReferenceEquals(posedStore, store);
        Span<int> cacheBlocks = stackalloc int[16];
        Span<uint> cacheMasks = stackalloc uint[16];
        cacheBlocks.Fill(-1);
        Span<uint> bits = stackalloc uint[1];
        int current = ADOBase.controller.currentSeqID, residentCount = Residents.Count;
        int turn = residentCount == 0 ? 0 : audit++ % residentCount;
        int anchorEnd = regroup ? -1 : anchors.Count;
        for (int i = 0; i < residentCount; i++)
        {
            var f = Residents[i];
            bool anchored = anchorEnd >= 0 ? i < anchorEnd : anchors.Count != 0 && anchors.Contains(f.seqID);
            if (staticTrack && !NeedsVisuals(f, anchored)) continue;
            // Hits recolor the renderers around the planets. Any other foreign write lasts until that tile's turn.
            int far = Math.Abs(f.seqID - current);
            if (known && turn-- != 0 && (far > 8 || far > 1 && !NeedsVisuals(f, anchored)))
            {
                int b = f.seqID >> 5, slot = b & 15;
                uint moved;
                if (cacheBlocks[slot] == b) moved = cacheMasks[slot];
                else
                {
                    int first = b << 5;
                    moved = store.TryPoseChanges(in posed, time, first, Math.Min(first + 32, store.Count), bits) ? bits[0] : ~0u;
                    cacheBlocks[slot] = b;
                    cacheMasks[slot] = moved;
                }
                if ((moved & (1u << (f.seqID & 31))) == 0) continue;
            }
            Sample(f.seqID, time, out _, out var p);
            Pose(f, in p, false, anchored);
        }
        posed = store.StampPose(time);
        posedStore = store;
    }

    // UpdatePosition also calls SetRotation, SetScale and ApplyColor. Share one
    // evaluation across the reads, without a per-floor map or a decoration update loop.
    internal ref readonly TilePose Decoration(int id, double time, bool editing)
    {
        if (id != decorationId || time != decorationTime || decorationRevision != Store.Revision ||
            decorationFrame != Store.FrameVersion || editing != decorationEditor)
        {
            if (editing)
            {
                Borrower.Document.ReadEditor(id, ADOFAI.LevelEventType.None, out var visual);
                decorationPose = visual.Pose;
            }
            else Store.Eval(id, time, out decorationPose);
            decorationPose.Position = FloorWorldPosition(decorationPose.Position);
            decorationTime = time;
            decorationRevision = Store.Revision;
            decorationFrame = Store.FrameVersion;
            decorationEditor = editing;
            decorationId = id;
        }
        return ref decorationPose;
    }

    // Physical floors are children of the translated maker. Preserve the float
    // rounding of writing Transform.position and then reading it back.
    internal static Vector3 FloorWorldPosition(Vector3 position)
    {
        var parent = Maker.transform;
        return parent.TransformPoint(parent.InverseTransformPoint(position));
    }

    internal void ResetAttempt()
    {
        foreach (var floor in Residents)
        {
            Restore(floor);
            floor.lastTaps.Clear();
            floor.isTweening = floor.isFading = floor.isChangingGlowMult = false;
            floor.floorRenderer.renderer.sortingLayerName = "Floor";
            floor.floorRenderer.material.SetFloat("_FlashColor", 0);
            floor.floorRenderer.material.SetFloat("_Flash", 0);
        }
    }

    private static void Stop(scrFloor f)
    {
        f.StopAllCoroutines();
        f.CancelInvoke();
        DOTween.Kill(f);
        DOTween.Kill(f.thisTransform);
        DOTween.Kill(f.floorRenderer.material);
        foreach (var t in f.moveTweens.Values) t?.Kill();
        f.moveTweens.Clear();
        VirtualAttachmentsBridge.RemoveHold(f);
    }

    // A native component can own a delayed Destroy or closure. Never carry an attached child
    // (including an indicator or portal) to a different logical floor.
    private bool Retire(scrFloor f) => f.thisTransform.childCount != prefabChildren || f.multiplanetLine ||
        f.dummyPlanets.Count != 0 || f.TryGetComponent<ffxPlusBase>(out _);

    private bool Recycle(scrFloor f, bool reuse)
    {
        if (Retire(f))
        {
            Stop(f);
            f.gameObject.SetActive(false);
            Object.Destroy(f.floorRenderer.material);
            Object.Destroy(f.gameObject);
            return false;
        }
        ResetFloor(f, reuse);
        (reuse ? reassign : spare).Push(f);
        return reuse;
    }

    private void ResetFloor(scrFloor f, bool reuse)
    {
        bool clean = reuse && !NeedsVisuals(f) && !f.isTweening && !f.isFading &&
            !f.isChangingGlowMult && f.moveTweens.Count == 0 && f.plusEffects.Count == 0 &&
            f.holdRenderer is null && f.targetDecorations.Count == 0 && !f.IsInvoking();
        if (!clean) Stop(f);
        if (!reuse) f.gameObject.SetActive(false);
        if (f.coll && f.coll.enabled) f.coll.enabled = false;
        f.plusEffects.Clear();
        VirtualEventHost.ClearBuckets(f);
        f.targetDecorations.Clear();
        f.freeroamFloors.Clear();
        f.lastTaps.Clear();
        f.setHitsound = f.setGameSound = null;
        f.customTexture = null;
        if (!clean)
        {
            f.floorRenderer.material.SetFloat("_FlashColor", 0);
            f.floorRenderer.material.SetFloat("_Flash", 0);
        }
        // LightUp can move an otherwise clean floor to FloorTop.
        if (!clean || f.hasLit) f.floorRenderer.renderer.sortingLayerName = "Floor";
        f.collShouldBeEnabled = true;
        f.tapsNeeded = 1;
        f.tapsSoFar = 0;
        f.isTweening = f.isFading = f.isChangingGlowMult = false;
        f.seqID = -1;
    }

    internal void Clear()
    {
        foreach (var f in Residents)
        {
            // A Unity-destroyed proxy can still occupy its managed slot during scene teardown.
            if (Owns(f)) Slots[f.seqID] = null;
            if (!f) continue;
            Stop(f);
            Object.Destroy(f.floorRenderer.material);
        }
        foreach (var f in spare) if (f) Object.Destroy(f.floorRenderer.material);
        if (reassign != null)
        {
            foreach (var f in reassign) if (f) Object.Destroy(f.floorRenderer.material);
            reassign.Clear();
        }
        Residents.Clear();
        spare.Clear();
        decorationId = -1;
        anchors.Clear();
        ui?.Clear();
        leases.Clear();
        if (root) { root.SetActive(false); Object.Destroy(root); }
    }
}
