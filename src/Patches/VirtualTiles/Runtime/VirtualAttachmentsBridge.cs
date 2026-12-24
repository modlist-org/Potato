using System;
using System.Collections;
using System.Collections.Generic;
using DG.Tweening;
using UnityEngine;
using Object = UnityEngine.Object;
using static Potato.VirtualTileRuntime;

namespace Potato;

internal sealed partial class VirtualFloorStore
{
    // Play needs just the timing columns and sparse exceptions, not millions of full FloorSamples.
    internal void IndexGameplay(float pitch, HitSound sound, HashSet<int> anchors,
        List<int> transitions, List<int> spins, List<int> conditionals, List<int> barriers)
    {
        bool checkVoices = !PotatoHitsoundPremixer.Enabled && (sound != HitSound.None || sounds.Count != 0);
        double[] window = checkVoices ? new double[8192] : null;
        long ticks = 0;
        int change = 0, voice = 0, hold = -3, fast = 0, safe = -1;
        uint prior = 0;
        double last = -100;
        for (int i = 0; i < Count; i++)
        {
            uint bits = flags[i];
            double time = entryTime[i];
            double delta = time - last;
            if (delta > .001 && delta <= .125 * pitch) fast++;
            last = time;
            if (safe < 0 && (bits & Safe) != 0) safe = i;
            if ((bits & (HasHold | HasExtra)) != 0)
            {
                Read(i, out var f);
                if (f.Next < 0 && (f.HoldLength >= 0 || f.ExtraBeats > 0))
                    throw new FormatException("Terminal hold or pause needs a successor");
                if (f.HoldLength > 325) throw new FormatException("Hold exceeds the native 16-bit mesh index limit");
                if (f.HoldLength >= 0) hold = i;
                if (f.CountdownTicks > 0)
                {
                    if ((ticks += f.CountdownTicks) > 262144) throw new FormatException("Countdown budget exceeded");
                    VirtualAttachmentsBridge.Countdowns.Add(i);
                }
            }
            if (checkVoices)
            {
                if (change < sounds.Count && sounds[change].Id == i)
                {
                    var record = sounds[change++];
                    if (i > 0 && record.GameSound != GameSound.Midspin) sound = record.HitSound;
                }
                if (i > 0 && (bits & Mid) == 0 && sound != HitSound.None && i - hold > ((prior & Mid) != 0 ? 2 : 1))
                {
                    int slot = voice % window.Length;
                    double at = time / songPitch;
                    if (voice >= window.Length && at - window[slot] < 5)
                        throw new FormatException("More than 8192 hitsounds in five seconds");
                    window[slot] = at;
                    voice++;
                }
            }
            if ((bits & Mid) != 0) spins.Add(i);
            else if (i > 0 && (bits & (ShouldAuto | Auto)) is ShouldAuto or Auto)
                throw new FormatException("Unsupported hit rank policy");
            if ((bits & Conditional) != 0) conditionals.Add(i);
            if (((prior ^ bits) & Three) != 0)
            {
                transitions.Add(i);
                if (anchors.Add(i) && anchors.Count > VirtualFloorProxyPool.AnchorLimit)
                    throw new FormatException("Planet anchor budget exceeded");
            }
            if ((bits & (HasHold | HasExtra | HasTaps | Free | Hit | Conditional | End)) != 0 ||
                (bits & (Mid | Three)) == (Mid | Three) ||
                ((prior ^ bits) & (Three | Auto)) != 0) barriers.Add(i);
            prior = bits;
        }
        VirtualAttachmentsBridge.FastPresses = fast;
        VirtualAttachmentsBridge.Safe = safe;
        ResetBursts();
        for (int i = 1; i < runs.Count; i++)
            if (runs[i].Radius != runs[i - 1].Radius) barriers.Add(runs[i].First);
    }
}

internal static class VirtualAttachmentsBridge
{
    private static readonly List<int> transitions = new(), conditionals = new(), spins = new(), portals = new();
    private static readonly List<int> barriers = new();
    private static readonly List<scrFloor> multi = new();
    internal static readonly List<int> Countdowns = new();
    internal static int FastPresses, Safe;
    private static int activeGrid = -1;
    private static float indexedPitch;
    private static GameObject holds;

    internal static void Index(VirtualFloorStore store, float pitch, HashSet<int> anchors, HitSound sound = HitSound.None,
        HashSet<int> blocking = null)
    {
        ReleaseIndex();
        indexedPitch = pitch;
        // Other anchors, including portal icons, only pin a proxy. Bursts can cross them.
        barriers.AddRange(blocking ?? anchors);
        for (int i = 0; i < store.SourceCount; i++)
        {
            var e = store.Materialize(i);
            if (e.eventType != ADOFAI.LevelEventType.SetFloorIcon || !e.active ||
                e.Get<CustomFloorIcon>("icon") != CustomFloorIcon.Portal) continue;
            if (anchors.Add(e.floor) && anchors.Count > VirtualFloorProxyPool.AnchorLimit)
                throw new FormatException("Portal anchor budget exceeded");
            portals.Add(e.floor);
        }
        store.IndexGameplay(pitch, sound, anchors, transitions, spins, conditionals, barriers);
        barriers.Sort();
    }

    internal static int BurstEnd(int start, int end)
    {
        int i = Lower(barriers, start + 1);
        return i == barriers.Count ? end : Math.Min(end, barriers[i]);
    }

    internal static int SpinCount(int first, int end) => Lower(spins, end) - Lower(spins, first);

    internal static int MarkSpins(int start, int end, HitMargin[] margins, int offset)
    {
        // A midspin suppresses the *next* judgment, not the hit that enters it.
        int first = Lower(spins, start), last = Lower(spins, end);
        for (int i = first; i < last; i++) margins[offset + spins[i] - start] = HitMargin.Midspin;
        return last - first;
    }

    internal static void Bind(float pitch)
    {
        if (indexedPitch != pitch) VirtualEventHost.Validate(Store, Game.levelData, pitch);
        multi.Clear();
        foreach (int id in portals) Pool.Anchor(id);
        foreach (int id in transitions) multi.Add(Pool.Anchor(id));
    }

    internal static List<scrFloor> Changes(List<scrFloor> original)
    {
        if (!Owns(original)) return original;
        foreach (var f in multi)
        {
            f.dummyPlanets.Clear();
            f.multiplanetLine = null;
        }
        return multi;
    }

    private static int Lower(List<int> list, int id)
    {
        int i = list.BinarySearch(id);
        return i < 0 ? ~i : i;
    }

    internal static int NextTransition(int id)
    {
        if (transitions.Count == 0) return -1;
        int i = Lower(transitions, id + 1);
        return i == transitions.Count ? -1 : transitions[i];
    }

    internal static int Conditional(int id)
    {
        if (!Active) return id;
        int i = Lower(conditionals, id + 1);
        return i == 0 ? 0 : conditionals[i - 1];
    }

    internal static int NextNonSpin(int id)
    {
        int first = Lower(spins, id), lo = first, hi = spins.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (spins[mid] == id + mid - first) lo = mid + 1;
            else hi = mid;
        }
        return Math.Min(Store.Count - 1, id + lo - first);
    }

    internal static bool SystemScrub(PlanetarySystem __instance, int __0, float? __1, bool __2)
    {
        if (!Live) return true;
        if (!Running || (uint)__0 >= Store.Count) return false;
        Window(__0);
        var chosen = __instance.planetList[0];
        int planets = 2, first = 1;
        __instance.SetNumPlanets(2, chosen, 0);
        void Advance(int end)
        {
            int steps = end - first - 2 * SpinCount(first, end);
            for (int i = (steps % planets + planets) % planets; i > 0; i--) chosen = chosen.next;
            first = end;
        }
        foreach (var f in multi)
        {
            if (f.seqID > __0) break;
            int id = Math.Max(1, f.seqID);
            if (id > __0) continue;
            Advance(id);
            Store.Read(id, out var sample);
            if (planets != sample.NumPlanets) __instance.SetNumPlanets(planets = sample.NumPlanets, chosen, id);
        }
        Advance(__0 + 1);
        __instance.chosenPlanet = chosen;
        chosen.ScrubToFloorNumber(__0, __1, __2);
        return false;
    }

    internal static bool Cleanup(int last)
    {
        var c = ADOBase.controller;
        foreach (var p in c.dummyPlanets)
            if (p && p.attachedDummyFloor > 0 && p.attachedDummyFloor <= last && p.ring.enabled) p.Destroy();
        foreach (var line in c.multiPlanetLines)
            if (line && line.transform.parent && line.transform.parent.TryGetComponent<scrFloor>(out var f)
                && f.seqID > 0 && f.seqID <= last) line.enabled = false;
        return true;
    }

    internal sealed class HitList : IReadOnlyList<scrFloor>
    {
        public int Count => Store.PlayerHitCount;
        public scrFloor this[int i] => VirtualTileModule.At(Pool.Slots, Store.HitSelect(i));
        public IEnumerator<scrFloor> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal static bool DrawHolds(scrLevelMaker __instance, bool __0)
    {
        if (__instance != Maker || !Live) return true;
        if (!Ready) return false;
        SyncHolds();
        if (__0)
            foreach (var f in Pool.Residents)
                if (f.holdRenderer) f.holdRenderer.Unfill();
        return false;
    }

    internal static void SyncHolds()
    {
        Pool.HoldsChanged = false;
        if (Store.Holds.Count == 0) return;
        foreach (var f in Pool.Residents)
        {
            if (f.holdLength < 0 || !f.nextfloor || !f.prevfloor ||
                f.nextfloor.freeroam && f.nextfloor.freeroamFloors.Count == 0)
            {
                if (f.holdRenderer) RemoveHold(f);
                continue;
            }
            if (f.holdRenderer) continue;
            if (!holds)
            {
                holds = Maker.holdContainer = new GameObject("Virtual Holds");
                holds.transform.SetParent(Maker.transform, false);
            }
            var go = f.holdGO = new GameObject("Hold");
            go.transform.SetParent(holds.transform, false);
            var hold = f.holdRenderer = go.AddComponent<scrHoldRenderer>();
            hold.m_mesh = go.AddComponent<MeshFilter>().mesh;
            hold.m_meshRenderer = go.AddComponent<MeshRenderer>();
            var mat = new Material(RDConstants.data.holdShader) { renderQueue = 2900 };
            mat.SetTexture("_MainTex", Maker.lm2.holdTex);
            hold.m_meshRenderer.sharedMaterial = mat;
            hold.startFloor = f;
            hold.CreateMesh();
            hold.Start();
        }
    }

    internal static void RemoveHold(scrFloor f)
    {
        if (!f.holdRenderer) return;
        var h = f.holdRenderer;
        h.gameObject.SetActive(false);
        DOTween.Kill(h);
        if (h.TryGetComponent<LineRenderer>(out var circle)) Object.Destroy(circle.sharedMaterial);
        Object.Destroy(h.m_mesh);
        Object.Destroy(h.m_meshRenderer.sharedMaterial);
        Object.Destroy(h.gameObject);
        f.holdGO = null;
        f.holdRenderer = null;
    }

    internal static void Grids()
    {
        foreach (var r in Store.Regions)
        {
            var f = Pool.Anchor(r.Id);
            Pool.Anchor(r.Id + 1);
            Maker.listFreeroam.Add(new FreeroamArea(f));
            Maker.listFreeroamStartTiles.Add(f);
        }
        SyncGrid(StartId);
    }

    internal static void SyncGrid(int id)
    {
        if (Maker.listFreeroam.Count == 0) return;
        int first = 0, end = Store.Regions.Count;
        while (first < end)
        {
            int mid = (first + end) >> 1;
            if (Store.Regions[mid].Id < id) first = mid + 1;
            else end = mid;
        }
        int next = first < Store.Regions.Count && Store.Regions[first].Id - id <= 8 ? first : -1;
        if (next == activeGrid) return;
        ReleaseGrid();
        activeGrid = next;
        if (next < 0) { SyncHolds(); return; }
        var parent = Maker.listFreeroamStartTiles[next];
        Maker.MakeFreeroamGrid(parent);
        int tail = Maker.listFreeroam.Count - 1;
        var grid = Maker.listFreeroam[next] = Maker.listFreeroam[tail];
        Maker.listFreeroam.RemoveAt(tail);
        Maker.listFreeroamStartTiles.RemoveAt(tail);
        for (int i = 0; i < grid.Count; i++)
        {
            var cell = grid[i];
            Store.ReadCell(next, i, out var f);
            cell.freeroamRegion = next;
            cell.isWarning = f.Warning;
            cell.unstable = f.Unstable;
            cell.isLandable = f.Landable;
            cell.freeroamRemoved = !f.Landable;
            cell.startPos = cell.transform.position = f.StartPos;
            cell.gameObject.SetActive(f.Landable);
            ApplyCellIcon(cell, f.Swirl);
            if (!f.Landable) continue;
            cell.coll = Object.Instantiate(RDConstants.data.collider180, cell.transform).GetComponent<Collider2D>();
            cell.coll.enabled = true;
        }
        SyncHolds();
    }

    internal static void ApplyCellIcon(scrFloor cell, bool swirl)
    {
        cell.floorIcon = swirl ? FloorIcon.Swirl : FloorIcon.None;
        if (cell.isLandable) cell.UpdateIconSprite();
        cell.isSwirl = swirl;
    }

    internal static void UpdateGrid()
    {
        if (activeGrid < 0) return;
        var grid = Maker.listFreeroam[activeGrid];
        bool paused = ADOBase.controller.paused;
        for (int i = 0; i < grid.Count; i++)
        {
            var f = grid[i];
            if (!f || !f.isLandable) continue;
            Store.EvalCell(activeGrid, i, TimeNow, out var p);
            f.thisTransform.position = p.Position;
            f.thisTransform.eulerAngles = p.Euler;
            f.thisTransform.localScale = p.Scale;
            ApplyCellVisuals(f, in p, paused);
        }
    }

    internal static void ApplyCellVisuals(scrFloor cell, in TilePose pose, bool paused)
    {
        // Generated cells skip scrFloor.LateUpdate, so publish the sampled fade here.
        cell.TweenOpacity(pose.Opacity, 0f);
        cell.glowMultiplier = pose.Glow;
        var renderer = cell.floorRenderer;
        var material = renderer ? renderer.material : null;
        if (material)
        {
            renderer.color = pose.Color;
            material.SetFloat(ShaderPropertyIds.Alpha, cell.opacity);
        }
        if (!paused && (material || renderer is not FloorMeshRenderer))
            cell.SetIconColor(new Color(1f, 1f, 1f, cell.opacity));
        if (!cell.isFake)
        {
            var glow = new Color(1f, 1f, 1f, cell.opacity * cell.glowMultiplier * .8f);
            if (cell.topGlow) cell.topGlow.color = glow;
            if (cell.bottomGlow) cell.bottomGlow.color = glow;
        }
        if (cell.outlineSprite)
            cell.outlineSprite.color = new Color(1f, 1f, 1f, cell.outline ? cell.opacity : 0f);
    }

    internal static void ReleaseGrid()
    {
        if (Maker && activeGrid >= 0 && activeGrid < Maker.listFreeroam.Count)
        {
            var grid = Maker.listFreeroam[activeGrid];
            foreach (var cell in grid.listFloors) if (cell) RetireCell(cell);
            if (grid.parentFloor) grid.parentFloor.freeroamFloors.Clear();
            grid.Clear();
        }
        activeGrid = -1;
    }

    internal static void Clear()
    {
        ReleaseGrid();
        if (Maker && Maker.listFreeroam.Count > 0) Maker.ClearFreeroam();
        if (holds)
        {
            foreach (var f in Pool.Residents) RemoveHold(f);
            Object.Destroy(holds);
            holds = null;
        }
        multi.Clear();
    }

    private static void RetireCell(scrFloor cell)
    {
        cell.gameObject.SetActive(false);
        DOTween.Kill(cell);
        DOTween.Kill(cell.transform);
        DOTween.Kill(cell.floorRenderer.material);
        foreach (var tween in cell.moveTweens.Values) tween?.Kill();
        Object.Destroy(cell.floorRenderer.material);
        Object.Destroy(cell.gameObject);
    }

    internal static void ReleaseIndex()
    {
        transitions.Clear();
        barriers.Clear();
        portals.Clear();
        spins.Clear();
        conditionals.Clear();
        Countdowns.Clear();
        FastPresses = 0;
        Safe = -1;
    }
}
