using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using static Potato.VirtualTileRuntime;

namespace Potato;

internal sealed partial class VirtualFloorStore
{
    // Each checkpoint holds the previous float exit and the double clock on arrival.
    // Neither can be recovered from chart time.
    private struct BurstPoint
    {
        internal float Exit;
        internal double Last, Through;
    }

    private const int BurstStride = 64;
    private BurstPoint[] burst;
    private int burstFirst, burstCount;
    private double burstBeat;

    internal void ResetBursts()
    {
        burstCount = 0;
        int length = (Count + BurstStride - 1) / BurstStride;
        if (burst == null || burst.Length < length) burst = new BurstPoint[length];
    }

    internal void IndexBursts(int start, int end, float exit, double origin, double beat)
    {
        SeedBurst(start + 1, exit, origin, beat);
        ExtendBurst(end);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double Snap(float exit, int sign, int planets, int priorSpin)
    {
        double correction = 0;
        if (planets > 2)
        {
            correction = scrMisc.GetInverseAnglePerBeatMultiplanet(planets) * sign;
            if (priorSpin != 0)
                correction -= 2 * scrMisc.GetInverseAnglePerBeatMultiplanet(Math.Abs(priorSpin)) * Math.Sign(priorSpin);
        }
        double angle = exit + (float)P;
        // Most float exits need at most two whole turns removed before the native mod.
        if (angle >= T) angle -= T;
        if (angle >= T) angle -= T;
        return M(0, angle, 1) + correction;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BurstAngles(int i, float exit, out double snapped, out double target)
    {
        uint bits = flags[i];
        int sign = (bits & Ccw) == 0 ? 1 : -1;
        uint prior = flags[i - 1];
        int spin = (prior & (Mid | Three)) != (Mid | Three) ? 0 : (prior & Ccw) == 0 ? 3 : -3;
        snapped = Snap(exit, sign, (bits & Three) == 0 ? 2 : 3, spin);
        target = snapped + angleLength[i] * sign;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceBurst(ref BurstPoint point, double snapped, double target, bool cw, double beat, float speed)
    {
        point.Exit = (float)target;
        point.Last += VirtualGameplayStep.HitTime(point.Exit, snapped, cw, beat, speed);
        // Zero-length spins can round backwards; only skip a prefix past every exit.
        if (point.Last > point.Through) point.Through = point.Last;
    }

    private BurstPoint Replay(BurstPoint point, int first, int end)
    {
        for (int i = first; i < end; i++)
        {
            BurstAngles(i, point.Exit, out double snapped, out double target);
            AdvanceBurst(ref point, snapped, target, (flags[i] & Ccw) == 0, burstBeat, speed[i]);
        }
        return point;
    }

    private void ExtendBurst(int end)
    {
        int i = burstFirst + (burstCount - 1) * BurstStride;
        for (; i + BurstStride <= end; i += BurstStride)
        {
            burst[burstCount] = Replay(burst[burstCount - 1], i, i + BurstStride);
            burstCount++;
        }
    }

    private BurstPoint BurstAt(int id)
    {
        int block = (id - burstFirst) / BurstStride;
        return Replay(burst[block], burstFirst + block * BurstStride, id);
    }

    private BurstPoint SeedBurst(int first, float exit, double origin, double beat)
    {
        if (burst == null) ResetBursts();
        // A seek, pause or external clock change can invalidate a previously indexed run.
        if (burstCount > 0 && beat == burstBeat && first >= burstFirst && first - burstFirst < burstCount * BurstStride)
        {
            var saved = BurstAt(first);
            if (saved.Exit == exit && saved.Last == origin) return saved;
        }
        burstFirst = first;
        burstBeat = beat;
        burstCount = 1;
        return burst[0] = new BurstPoint { Exit = exit, Last = origin, Through = origin };
    }

    internal int FindLanding(int start, double song, double origin, double rate, float? exit = null, double? beat = null)
    {
        int first = start + 1, limit = VirtualAttachmentsBridge.BurstEnd(start, Count - 1);
        if (first > limit) return start;
        var seed = SeedBurst(first, exit ?? (float)exitAngle[start], origin, beat ?? 60.0 / bpm / rate);
        // Live callers already tested the chosen planet, including any countdown windback.
        if (!exit.HasValue && song < origin)
        {
            bool cw = (flags[start] & Ccw) == 0;
            double angle = exitAngle[start] + (song - origin) / burstBeat * P * speed[start] * (cw ? 1 : -1);
            if (!VirtualGameplayStep.Due(cw, angle, exitAngle[start])) return start;
        }
        if (first == limit) return first;
        if (limit - burstFirst >= burstCount * BurstStride)
            ExtendBurst(Math.Min(limit, UpperBound(entryTime[first] + (song - origin) * rate) - 1));
        int lo = (first - burstFirst) / BurstStride;
        int hi = Math.Min(burstCount, (limit - burstFirst) / BurstStride + 1);
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (burst[mid].Through < song) lo = mid;
            else hi = mid;
        }
        // The native half-degree margin may admit more floors than UpperBound.
        int i = Math.Max(first, burstFirst + lo * BurstStride);
        var point = i == first ? seed : burst[lo];
        for (; i < limit; i++)
        {
            if (!AdvanceIfDue(ref point, i, song, burstBeat)) break;
            if (i + 1 == burstFirst + burstCount * BurstStride) burst[burstCount++] = point;
        }
        return i;
    }

    private bool AdvanceIfDue(ref BurstPoint point, int i, double song, double beat)
    {
        BurstAngles(i, point.Exit, out double snapped, out double target);
        bool cw = (flags[i] & Ccw) == 0;
        double angle = snapped + (song - point.Last) / beat * P * speed[i] * (cw ? 1 : -1);
        if (!VirtualGameplayStep.Due(cw, angle, target)) return false;
        AdvanceBurst(ref point, snapped, target, cw, beat, speed[i]);
        return true;
    }

    // Reject short runs without touching the checkpoint index, even if a seek or a clock change invalidated it.
    // The caller has already found the first tile due.
    internal bool RunDue(int count, int start, float exit, double last, double song, double beat)
    {
        if (VirtualAttachmentsBridge.BurstEnd(start, start + count) < start + count) return false;
        var point = new BurstPoint { Exit = exit, Last = last };
        for (int i = start + 1; i < start + count; i++)
            if (!AdvanceIfDue(ref point, i, song, beat)) return false;
        return true;
    }

    // Judgment text in a run merges into one label, so its visibility must not change inside the run.
    internal bool SameLabels(int start, int end)
    {
        uint changed = 0;
        for (int i = start + 2; i <= end; i++) changed |= flags[i] ^ flags[i - 1];
        return (changed & HideJudgment) == 0;
    }

    // Repeats MoveOneUnitInDirection, including its float rounding. False if a tile rotation affects the step.
    internal bool Walk(int start, int end, float exit, double song, ref Vector3 position)
    {
        for (int i = start + 1; i <= end; i++)
        {
            var a = StyleAt(i);
            if (a.Stick)
            {
                Read(i, out var floor);
                Eval(i, song, out var pose);
                if (floor.StartRot.z != 0 || pose.Euler.z != 0) return false;
            }
            position += new Vector3(Mathf.Sin(exit), Mathf.Cos(exit), 0f) * tileSize * a.Radius;
            BurstAngles(i, exit, out _, out double target);
            exit = (float)target;
        }
        return true;
    }

    internal double BurstTail(int end, out double snapped, out double target)
    {
        if (burstCount == 0 || end < burstFirst)
            SeedBurst(1, (float)exitAngle[0], entryTime[1], 60.0 / bpm);
        ExtendBurst(end);
        var point = BurstAt(end);
        BurstAngles(end, point.Exit, out snapped, out target);
        return point.Last;
    }
}

internal static class VirtualGameplayStep
{
    private const double Pi = 3.1415927410125732;
    private static readonly AccessTools.FieldRef<List<HitMargin>, HitMargin[]> Items =
        ListFields<HitMargin>.Bind<HitMargin[]>("_items");
    private static readonly AccessTools.FieldRef<List<HitMargin>, int> Size =
        ListFields<HitMargin>.Bind<int>("_size");
    private static readonly AccessTools.FieldRef<scrPlanet, scrPlanet> Moving =
        AccessTools.FieldRefAccess<scrPlanet, scrPlanet>("movingToNext");
    private static readonly AccessTools.FieldRef<scrPlanet, scrPlanet> Last =
        AccessTools.FieldRefAccess<scrPlanet, scrPlanet>("lastMovedPlanet");
    private static readonly AccessTools.FieldRef<scrPlanet, Tween> Cosmetic =
        AccessTools.FieldRefAccess<scrPlanet, Tween>("_cosmeticAngleTween");
    private static readonly AccessTools.FieldRef<scrHitErrorMeter, float> Average =
        AccessTools.FieldRefAccess<scrHitErrorMeter, float>("averageAngle");
    private static readonly AccessTools.FieldRef<scnEditor, int> Blinks =
        AccessTools.FieldRefAccess<scnEditor, int>("ottoBlinkCounter");
    private const int Long = 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double HitTime(float exit, double snapped, bool clockwise, double crotchet, double speed) =>
        (exit - snapped) * (clockwise ? 1 : -1) / Pi * crotchet / speed;

    internal static void StepHit(double oldSnapped, float exit, double oldSpeed, bool clockwise,
        double crotchet, in FloorSample prior, in FloorSample floor, ref double lastHit,
        out double snapped, out double target)
    {
        int sign = floor.CCW ? -1 : 1;
        int spin = prior.MidSpin ? prior.NumPlanets * (prior.CCW ? -1 : 1) : 0;
        snapped = VirtualFloorStore.Snap(exit, sign, floor.NumPlanets, spin);
        target = snapped + floor.AngleLength * sign;
        lastHit += HitTime(exit, oldSnapped, clockwise, crotchet, oldSpeed);
    }

    internal static bool Due(bool cw, double angle, double target)
    {
        float epsilon = .5f * ((float)Pi / 180f);
        return cw ? angle > target - epsilon : angle < target + epsilon;
    }

    private static scrFloor preparedLanding;

    // Mono's scalar Fill is slower on long runs. Copy only initialized, non-overlapping spans.
    internal static void FillRun<T>(Span<T> run, T value) where T : unmanaged
    {
        int written = Math.Min(run.Length, 32);
        run.Slice(0, written).Fill(value);
        while (written < run.Length)
        {
            int length = Math.Min(written, run.Length - written);
            run.Slice(0, length).CopyTo(run.Slice(written));
            written += length;
        }
    }

    // Returns how many of the margins are midspins.
    internal static int Record(scrMarginTracker tracker, int start, int end, bool automatic)
    {
        int count = end - start;
        var score = automatic ? HitMargin.Auto : HitMargin.XPerfect;
        var list = tracker.hitMargins;
        int from = list.Count, size = checked(from + count);
        if (list.Capacity < size) list.Capacity = Math.Max(size, list.Capacity * 2);
        // Add once to invalidate outstanding enumerators; Reserve normally owns the whole buffer.
        list.Add(score);
        var buffer = Items(list);
        FillRun(buffer.AsSpan(from + 1, count - 1), score);
        int spins = VirtualAttachmentsBridge.MarkSpins(start, end, buffer, from);
        Size(list) = size;
        tracker.hitMarginsCount[(int)HitMargin.Midspin] += spins;
        tracker.hitMarginsCount[(int)score] += count - spins;
        tracker.lastAddedHitMargin = buffer[size - 1];
        if (!automatic)
        {
            tracker.playerHitMarginCount += count - spins;
            tracker.xScore += (count - spins) * HitMargin.XPerfect.ToXScore();
        }
        return spins;
    }

    internal static int Landing(VirtualFloorStore store, int start, double song, double origin, double rate) =>
        store.FindLanding(start, song, origin, rate);

    internal static double Tail(VirtualFloorStore store, int end, out FloorSample floor,
        out double snapped, out double target)
    {
        store.Read(end, out floor);
        return store.BurstTail(end, out snapped, out target);
    }

    internal static void Prepare()
    {
        // An unrecognised hook keeps every hit native, and no landing goes past the portal.
        if (!Running || scrController.coopMode || RDC.useOldAuto || VirtualModCompat.Unknown) return;
        var player = ADOBase.controller.playerOne;
        var sys = player.planetarySystem;
        var chosen = sys.chosenPlanet;
        double beat = ADOBase.conductor.crotchetAtStart;
        if (!chosen || !Pool.Owns(chosen.currfloor) || !RDC.auto && !chosen.currfloor.auto || beat <= 0 || sys.speed <= 0 ||
            chosen.currfloor.seqID + 9 >= Store.Count) return;
        float exit = (float)chosen.targetExitAngle;
        double origin = player.lastHit + HitTime(exit, chosen.snappedLastAngle, sys.isCW, beat, sys.speed);
        Store.IndexBursts(chosen.currfloor.seqID, PortalId, exit, origin, beat);
    }

    // Two due tiles are enough when the skipped native hit leaves no trace. Otherwise keep up to eight hits native.
    // An unrecognised hook must see every hit, so no run is long enough.
    private static int Shortest(PlanetarySystem sys)
    {
        if (VirtualModCompat.Unknown) return Store.Count;
        var vfx = scrVfx.instance;
        var meter = ADOBase.controller.errorMeter;
        if (!Main.Settings.DOTweenBatchAndHudHandles || sys.planetList.Count != 2 ||
            vfx.tileFlashStyle == TileFlashStyle.Rando || vfx.overrideStyle == TileOverrideStyle.RandomChoice ||
            VirtualAvatarCanvas.instance || meter && Average(meter) != 0) return Long;
        foreach (var planet in sys.planetList) if (planet.planetRenderer.emojiMode) return Long;
        return 2;
    }

    // Native autoplay blinks once for each landing that is not a midspin. The sprite depends on the count's parity.
    private static void SkipBlinks(int start, int end)
    {
        var editor = scnEditor.instance;
        int count = end - start - VirtualAttachmentsBridge.SpinCount(start + 1, end + 1);
        if (!editor || count == 0) return;
        // A midspin landing does not blink, so the last skipped blink stays visible.
        bool visible = VirtualAttachmentsBridge.SpinCount(end + 1, end + 2) != 0;
        Blinks(editor) += visible ? count - 1 : count;
        if (visible) editor.OttoBlink();
    }

    internal static bool Otto(scrPlayer __instance, long? __0)
    {
        if (!Live || !Running || Items == null || Size == null || RDC.useOldAuto || scrController.coopMode ||
            GCS.d_stationary || GCS.d_drumcontroller || GCS.typingMode || GCS.bb || ADOBase.isMobile) return true;
        var p = __instance;
        var ctrl = ADOBase.controller;
        var sys = p.planetarySystem;
        var c = ADOBase.conductor;
        var chosen = sys.chosenPlanet;
        if (!chosen) return true;
        if (!__0.HasValue && (!RDC.auto && chosen.currfloor?.auto != true ||
            !Due(sys.isCW, chosen.angle, chosen.targetExitAngle))) return true;
        // Editor Play leaves the controller disabled, so currentState stays stale. The state machine is live.
        if (!p.alive || !p.responsive || p.isReunifying || !ctrl.gameworld || ctrl.paused || p.holding ||
            ctrl.currentState != States.PlayerControl && ctrl.state != States.PlayerControl || ctrl.conditionalFloor && ctrl.conditionalFloor.perfectEffects.Count != 0 ||
            ctrl.noFailInfiniteMargin || p.invincible || p.keyLimiterOverCounter > 0 || p.tapsOnThisFloor != 0 ||
            p.missesOnCurrFloor.Count != 0 || ctrl.multipressAndHasPressedFirstPress || p.failBar.DidFail(false) ||
            ADOBase.playerManager.deadPlayersQueue.Count != 0 || c.crotchetAtStart <= 0 ||
            !Pool.Owns(chosen.currfloor)) return true;
        int shortest = Shortest(sys);
        if (chosen.currfloor.seqID + shortest >= Store.Count) return true;
        double song = c.songposition_minusi, crotchet = c.crotchetAtStart;
        bool async = __0.HasValue && AsyncInputManager.isActive && AsyncInputManager.offsetTickUpdated;
        float exit = (float)chosen.targetExitAngle;
        double origin = p.lastHit + HitTime(exit, chosen.snappedLastAngle, sys.isCW, crotchet, sys.speed);
        // Reject normal play using the timing columns, before decoding a full floor.
        if (!async && !Store.RunDue(shortest, chosen.currfloor.seqID, exit, origin, song, crotchet)) return true;
        Store.Read(chosen.currfloor.seqID, out var current);
        if (!RDC.auto && (!current.Auto || !chosen.currfloor.nextfloor || !chosen.currfloor.nextfloor.auto) ||
            current.NumPlanets != sys.planetList.Count ||
            current.HoldLength >= 0 || current.FreeRoam || current.ExtraBeats != 0 ||
            current.MidSpin != p.midspinInfiniteMargin || sys.speed != current.Speed ||
            sys.isCW == current.CCW || Cosmetic(chosen).IsActive()) return true;
        if (async) AsyncInputUtils.AdjustAngle(p, __0.Value);
        if (!Due(sys.isCW, chosen.angle, chosen.targetExitAngle)) return true;
        // Async input runs before the conductor updates the song position, so that still holds the last frame's time.
        // Native rereads the event clock before every hit. Capping at the song would leave each hit native.
        double until = async ? AsyncInputUtils.GetSongPosition(c, AsyncInputManager.targetSongTick) : song;
        if (async && !Store.RunDue(shortest, current.Id, exit, origin, until, crotchet)) return true;
        double rate = 60.0 / c.bpm / crotchet;
        int landing = Math.Min(PortalId, Store.FindLanding(current.Id, until, origin, rate, exit, crotchet));
        if (!RDC.auto && landing > current.Id)
        {
            Store.Read(landing, out var boundary);
            if (!boundary.Auto) landing--;
        }
        if (QuartzHooks.Stops(current.Auto)) return true;
        // The last hit stays native, with its callbacks.
        if (landing - current.Id < Long)
        {
            // Hits that leave a midspin show no judgment. End on one that does, as the merged label needs it.
            while (landing - current.Id >= shortest && VirtualAttachmentsBridge.SpinCount(landing - 1, landing) != 0) landing--;
            if (landing - current.Id < shortest || !Store.SameLabels(current.Id, landing)) return true;
        }
        int end = landing - 1;
        double last = Tail(Store, end, out var floor, out double snapped, out double target);
        double angle = snapped + (Math.Max(song, until) - last) / crotchet * Pi * floor.Speed * (floor.CCW ? -1 : 1);
        if (!Due(!floor.CCW, angle, target)) return true;

        // Three-planet reversals are barriers. With two planets either direction picks the same neighbor.
        int n = current.NumPlanets;
        var center = chosen;
        for (int i = (end - current.Id) % n; i > 0; i--) center = center.next;
        var previous = center.prev;
        var pivot = chosen.transform.position;
        var originPos = current.StartPos - current.OffsetPos;
        var position = pivot + (floor.StartPos - floor.OffsetPos - originPos) * floor.RadiusScale;
        if (landing - current.Id < Long)
        {
            position = pivot;
            if (!Store.Walk(current.Id, end, exit, TimeNow, ref position)) return true;
        }
        Window(landing, n == 2);
        Land(current.Id, end, HitMargin.XPerfect);
        int spins = Record(p.marginTracker, current.Id, end, current.Auto);
        previous.currfloor = Pool.Slots[end - 1];
        center.currfloor = Pool.Slots[end];
        if (n == 3)
        {
            // The native landing overwrites only one neighbor; leave neither pointing at the old window.
            var other = center.next;
            other.currfloor = Pool.Slots[end - 2];
            previous.transform.position = previous.storedPosition = pivot +
                (previous.currfloor.startPos - previous.currfloor.offsetPos - originPos) * floor.RadiusScale;
            other.transform.position = other.storedPosition = pivot +
                (other.currfloor.startPos - other.currfloor.offsetPos - originPos) * floor.RadiusScale;
        }
        center.transform.position = center.storedPosition = position;
        Moving(previous) = center;
        Last(center) = previous;
        center.SetSnappedLastAngle(snapped);
        center.SetTargetExitAngle(target);
        center.angle = angle;
        sys.chosenPlanet = center;
        sys.speed = floor.Speed;
        sys.isCW = !floor.CCW;
        ctrl.currentSeqID = ctrl.lastCamPulseFloor = end;
        ctrl.rotationEase = floor.PlanetEase;
        ctrl.rotationEaseParts = floor.EaseParts;
        ctrl.rotationEasePartBehavior = floor.EaseBehavior;
        p.midspinInfiniteMargin = floor.MidSpin;
        p.lastHit = last;
        p.actualLastHit = song;
        p.keyTimes.Clear();
        bool auto = RDC.auto;
        preparedLanding = Pool.Slots[landing];
        try
        {
            RDC.auto = true;
            SkipBlinks(current.Id, end);
            QuartzHooks.Replay(current.Auto ? HitMargin.Auto : HitMargin.XPerfect, end - current.Id - spins);
            QuartzHooks.Replay(HitMargin.Midspin, spins);
            QuartzHooks.ReplayMoves(end - current.Id);
            p.Hit(__0, true);
        }
        finally { preparedLanding = null; RDC.auto = auto; }
        return false;
    }

    // A planet that sticks to its tile lands at the angle the tile has turned to, and the camera follows that point.
    internal static void Arrive(scrFloor __0)
    {
        if (!Live || !Running || Store.StaticTrack || !__0 || !__0.stickToFloor || !Pool.Owns(__0) ||
            !Store.EvalLanding(__0.seqID, Time.time, Time.timeAsDouble, out var pose) || __0.tweenRot.Equals(pose.Euler)) return;
        __0.thisTransform.eulerAngles = __0.tweenRot = pose.Euler;
    }

    internal static void Landed(scrFloor __0)
    {
        if (!Live || !Running || !Pool.Owns(__0)) return;
        Capture(__0);
        if (!ReferenceEquals(preparedLanding, __0)) LandWindow(__0.seqID);
        VirtualAttachmentsBridge.SyncGrid(__0.seqID);
    }

    private static scrFloor LookAhead(scrFloor floor)
    {
        if (!Live || !Running || !Pool.Owns(floor) || !floor.midSpin) return floor;
        int next = VirtualAttachmentsBridge.NextNonSpin(floor.seqID);
        return VirtualTileModule.At(Pool.Slots, next);
    }

    internal static IEnumerable<CodeInstruction> LookaheadIL(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var field = AccessTools.Field(typeof(scrFloor), "nextfloor");
        int i = code.FindIndex(c => c.LoadsField(field));
        i = code.FindIndex(i + 1, c => c.LoadsField(field));
        if (i < 0 || !code[i + 1].IsStloc()) throw new InvalidOperationException("Hold lookahead changed");
        code.Insert(i + 1, CodeInstruction.Call(typeof(VirtualGameplayStep), nameof(LookAhead)));
        return code;
    }
}
