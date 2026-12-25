using System;
using System.Collections.Generic;
using System.Reflection;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace Potato;

// The timing columns of a physical floor list. Angles use the same arithmetic as virtual stepping.
internal sealed class BurstPlan
{
    internal const byte Ccw = 1, Mid = 2, Three = 4, Stop = 8;
    private const int Stride = 64;
    private const double Pi = 3.1415927410125732;

    // The chosen planet, plus the clock it landed on.
    internal struct State
    {
        internal double Angle, Snapped, Target, Last, Speed;
        internal bool CW;
    }

    // The float exit into a tile and the double clock on arrival. Neither can be recovered from chart time.
    private struct Point
    {
        internal float Exit;
        internal double Last, Through;
    }

    internal readonly int Count;
    private readonly double[] length;
    private readonly float[] speed;
    private readonly byte[] flags;
    private readonly Point[] points;
    private readonly List<int> stops = new();
    private int first, used;
    private double beat;

    internal BurstPlan(int count)
    {
        Count = count;
        length = new double[count];
        speed = new float[count];
        flags = new byte[count];
        points = new Point[count / Stride + 1];
    }

    // Call once per tile, in order.
    internal void Set(int i, double angleLength, float tileSpeed, byte bits)
    {
        if (i == Count - 1 || !(tileSpeed > 0) || float.IsInfinity(tileSpeed)) bits |= Stop;
        length[i] = angleLength;
        speed[i] = tileSpeed;
        flags[i] = bits;
        if ((bits & Stop) != 0) stops.Add(i);
    }

    internal bool Matches(int i, double angleLength, float tileSpeed, byte bits) =>
        length[i] == angleLength && speed[i] == tileSpeed && flags[i] == bits;

    private void Angles(int i, float exit, out double snapped, out double target)
    {
        byte bits = flags[i], prior = flags[i - 1];
        int sign = (bits & Ccw) == 0 ? 1 : -1;
        int spin = (prior & (Mid | Three)) != (Mid | Three) ? 0 : (prior & Ccw) == 0 ? 3 : -3;
        snapped = VirtualFloorStore.Snap(exit, sign, (bits & Three) == 0 ? 2 : 3, spin);
        target = snapped + length[i] * sign;
    }

    // MoveToNextFloor followed by Update_RefreshAngles.
    internal void Step(int i, ref State s, double song, double crotchet)
    {
        float exit = (float)s.Target;
        s.Last += VirtualGameplayStep.HitTime(exit, s.Snapped, s.CW, crotchet, s.Speed);
        Angles(i, exit, out s.Snapped, out s.Target);
        s.Speed = speed[i];
        s.CW = (flags[i] & Ccw) == 0;
        s.Angle = s.Snapped + (song - s.Last) / crotchet * Pi * s.Speed * (s.CW ? 1 : -1);
    }

    private bool AdvanceIfDue(ref Point point, int i, double song, double crotchet)
    {
        Angles(i, point.Exit, out double snapped, out double target);
        bool cw = (flags[i] & Ccw) == 0;
        double angle = snapped + (song - point.Last) / crotchet * Pi * speed[i] * (cw ? 1 : -1);
        if (!VirtualGameplayStep.Due(cw, angle, target)) return false;
        Advance(ref point, snapped, target, cw, crotchet, speed[i]);
        return true;
    }

    private static void Advance(ref Point point, double snapped, double target, bool cw, double crotchet, float speed)
    {
        point.Exit = (float)target;
        point.Last += VirtualGameplayStep.HitTime(point.Exit, snapped, cw, crotchet, speed);
        if (point.Last > point.Through) point.Through = point.Last;
    }

    private static Point Leave(in State s, double crotchet)
    {
        float exit = (float)s.Target;
        double last = s.Last + VirtualGameplayStep.HitTime(exit, s.Snapped, s.CW, crotchet, s.Speed);
        return new Point { Exit = exit, Last = last, Through = last };
    }

    private int Limit(int start)
    {
        int i = stops.BinarySearch(start + 1);
        if (i < 0) i = ~i;
        return i == stops.Count ? Count - 1 : stops[i];
    }

    // Reject ordinary play without touching the checkpoints. The caller has tested the first hit.
    internal bool Reaches(int start, in State s, double song, double crotchet, int hits)
    {
        if (start + hits > Limit(start)) return false;
        var point = Leave(s, crotchet);
        for (int i = start + 1; i < start + hits; i++)
            if (!AdvanceIfDue(ref point, i, song, crotchet)) return false;
        return true;
    }

    // The tile where native autoplay comes to rest, or the first tile that needs a native landing.
    internal int Landing(int start, in State s, double song, double crotchet)
    {
        int next = start + 1, limit = Limit(start);
        if (next > limit) return start;
        var seed = Seed(next, Leave(s, crotchet), crotchet);
        int lo = (next - first) / Stride, hi = Math.Min(used, (limit - first) / Stride + 1);
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (points[mid].Through < song) lo = mid;
            else hi = mid;
        }
        int i = Math.Max(next, first + lo * Stride);
        var point = i == next ? seed : points[lo];
        for (; i < limit; i++)
        {
            if (!AdvanceIfDue(ref point, i, song, crotchet)) break;
            if (i + 1 == first + used * Stride) points[used++] = point;
        }
        return i;
    }

    // Checkpoints extend as bursts pass them. A seek, pause or clock change starts a new run.
    private Point Seed(int next, Point point, double crotchet)
    {
        if (used > 0 && crotchet == beat && next >= first && next - first < used * Stride)
        {
            int block = (next - first) / Stride;
            var saved = points[block];
            for (int i = first + block * Stride; i < next; i++)
            {
                Angles(i, saved.Exit, out double snapped, out double target);
                Advance(ref saved, snapped, target, (flags[i] & Ccw) == 0, beat, speed[i]);
            }
            if (saved.Exit == point.Exit && saved.Last == point.Last) return saved;
        }
        first = next;
        beat = crotchet;
        used = 1;
        return points[0] = point;
    }
}

// Lands crossed physical tiles without repeating work that only the last hit of a frame can show.
// BeatAndFloorFastPathModule installs it.
internal static class PhysicalBurst
{
    private static readonly AccessTools.FieldRef<scrPlanet, scrPlanet> LastMoved =
        AccessTools.FieldRefAccess<scrPlanet, scrPlanet>("lastMovedPlanet");
    private static readonly AccessTools.FieldRef<scrPlanet, scrPlanet> Moving =
        AccessTools.FieldRefAccess<scrPlanet, scrPlanet>("movingToNext");
    private static readonly AccessTools.FieldRef<scrPlanet, Tween> Cosmetic =
        AccessTools.FieldRefAccess<scrPlanet, Tween>("_cosmeticAngleTween");
    private static readonly AccessTools.FieldRef<scrHitErrorMeter, float> Average =
        AccessTools.FieldRefAccess<scrHitErrorMeter, float>("averageAngle");
    private static readonly AccessTools.FieldRef<scnEditor, int> Blinks =
        AccessTools.FieldRefAccess<scnEditor, int>("ottoBlinkCounter");

    // A burst skips calls to these, except for its last hit.
    internal static readonly MethodBase[] skipped = Skipped();
    private static BurstPlan plan;
    private static List<scrFloor> source;
    private static int version, level;
    // Set when an unrecognised hook needs every hit, or when a recognised one needs its skipped calls replayed.
    private static bool replaced, observed;

    internal static void Reset()
    {
        // Texture and decoration resets also invalidate caches during a live attempt.
        if (level != LevelLifecycle.LevelGeneration) Drop();
        level = LevelLifecycle.LevelGeneration;
    }

    internal static void Apply(Harmony harmony)
    {
        static HarmonyMethod Patch(string name) => new(typeof(PhysicalBurst), name);
        Drop();
        level = LevelLifecycle.LevelGeneration;
        harmony.Patch(LevelLifecycle.Prepare, postfix: Patch(nameof(Drop)));
        harmony.Patch(GameplayIL.Method<scrController>("Start_Rewind", typeof(int)), postfix: Patch(nameof(Index)));
        harmony.Patch(GameplayIL.Method<scrPlayer>("OttoHoldHit", typeof(long?)), prefix: Patch(nameof(Otto)));
    }

    private static MethodBase[] Skipped()
    {
        var list = new List<MethodBase>();
        void Add(Type type, params string[] names)
        {
            foreach (var method in type.GetMethods(AccessTools.allDeclared))
                if (Array.IndexOf(names, method.Name) >= 0) list.Add(method);
        }
        Add(typeof(scrPlayer), "OttoHoldHit", "Hit", "HitInputEvent", "ClearMisses");
        Add(typeof(scrPlanet), "AutoShouldHitNow", "SwitchChosen", "MoveToNextFloor", "MoveOneUnitInDirection",
            "HandlePause", "GetMultipressPenalty", "Update_RefreshAngles");
        Add(typeof(scrMarginTracker), "AddHit", "AddHitInternal", "FinalizeAddHitInternal", "CalculatePercentAcc");
        Add(typeof(scrController), "UpdateHitErrorMeter");
        Add(typeof(scrHitErrorMeter), "AddHit");
        Add(typeof(scrHitTextManager), "ShowHitText");
        Add(typeof(scrCamera), "UpdateFollowCam", "Pulse");
        Add(typeof(PlanetRenderer), "ChangeFace");
        Add(typeof(scnEditor), "OttoBlink");
        return list.ToArray();
    }

    private static void CheckOwners()
    {
        VirtualModCompat.RefreshHooks();
        replaced = VirtualModCompat.UnknownHit;
        observed = QuartzHooks.Watching;
    }

    private static void Drop()
    {
        plan = null;
        source = null;
    }

    private static void Index(scrController __instance)
    {
        if (VirtualTileRuntime.Active || !LevelLifecycle.MainThread || !__instance.gameworld || !ADOBase.customLevel ||
            scrController.coopMode || ListFields<scrFloor>.Version == null || ADOBase.lm?.listFloors is not { Count: > 2 } floors)
        {
            Drop();
            return;
        }
        CheckOwners();
        // Angles can change with the countdown on every start. Effects only change with the list or Prepare.
        bool same = plan != null && ReferenceEquals(source, floors) && version == ListFields<scrFloor>.Version(floors);
        for (int i = 1; same && i < floors.Count; i++)
        {
            var f = floors[i];
            byte bits = Classify(f, floors[i - 1]);
            same = plan.Matches(i, f.angleLength, f.speed, bits) ||
                (bits & BurstPlan.Stop) == 0 && plan.Matches(i, f.angleLength, f.speed, (byte)(bits | BurstPlan.Stop));
        }
        if (same) return;
        Drop();
        var next = new BurstPlan(floors.Count);
        using var lease = ScratchList<ffxPlusBase>.Rent();
        for (int i = 0; i < floors.Count; i++)
        {
            var f = floors[i];
            if (!f || f.GetType() != typeof(scrFloor) || f.seqID != i || i > 0 &&
                (!ReferenceEquals(f.prevfloor, floors[i - 1]) || !ReferenceEquals(floors[i - 1].nextfloor, f))) return;
            byte bits = i == 0 ? BurstPlan.Stop : Classify(f, floors[i - 1]);
            if ((bits & BurstPlan.Stop) == 0 && f.TryGetComponent<ffxPlusBase>(out _))
            {
                f.GetComponents(lease.Value);
                foreach (var fx in lease.Value)
                    if (fx.runOnHit) bits |= BurstPlan.Stop;
            }
            next.Set(i, f.angleLength, f.speed, bits);
        }
        plan = next;
        source = floors;
        version = ListFields<scrFloor>.Version(floors);
    }

    // Stop marks any tile whose landing does more than move, score and light up.
    private static byte Classify(scrFloor f, scrFloor prior)
    {
        bool three = f.numPlanets == 3;
        int bits = (f.isCCW ? BurstPlan.Ccw : 0) | (f.midSpin ? BurstPlan.Mid : 0) | (three ? BurstPlan.Three : 0);
        if (f.holdLength > -1 || !(f.extraBeats <= 0) || f.tapsNeeded > 1 || f.freeroam || f.freeroamGenerated ||
            f.isportal || f.hasConditionalChange || f.radiusScale != prior.radiusScale || f.numPlanets != prior.numPlanets ||
            !three && f.numPlanets != 2 || three && (f.midSpin || f.isSwirl) || !f.nextfloor ||
            !(f.speed > 0) || float.IsInfinity(f.speed)) bits |= BurstPlan.Stop;
        return (byte)bits;
    }

    private static bool Otto(scrPlayer __instance, long? __0)
    {
        if (plan == null || replaced || VirtualTileRuntime.Active || !RDC.auto || RDC.useOldAuto) return true;
        var p = __instance;
        var sys = p.planetarySystem;
        var chosen = sys.chosenPlanet;
        if (!chosen) return true;
        var c = ADOBase.conductor;
        // With async input every update carries a tick, even when no key was pressed.
        bool async = __0.HasValue;
        if (async) AsyncInputUtils.AdjustAngle(p, __0.Value);
        if (!VirtualGameplayStep.Due(sys.isCW, chosen.angle, chosen.targetExitAngle)) return true;
        var ctrl = ADOBase.controller;
        var floors = ADOBase.lm.listFloors;
        var floor = chosen.currfloor;
        if (!ReferenceEquals(floors, source) || version != ListFields<scrFloor>.Version(floors) || !floor ||
            (uint)floor.seqID >= (uint)plan.Count || !ReferenceEquals(floors[floor.seqID], floor)) return true;
        int start = floor.seqID;
        double song = c.songposition_minusi, beat = c.crotchetAtStart, until = song;
        if (async)
        {
            if (!AsyncInputManager.isActive || !AsyncInputManager.offsetTickUpdated) return true;
            // The conductor has not updated the song position yet. See VirtualGameplayStep.Otto.
            until = AsyncInputUtils.GetSongPosition(c, AsyncInputManager.targetSongTick);
        }
        var s = new BurstPlan.State { Angle = chosen.angle, Snapped = chosen.snappedLastAngle, Target = chosen.targetExitAngle,
            Last = p.lastHit, Speed = sys.speed, CW = sys.isCW };
        if (!(beat > 0) || !plan.Reaches(start, s, until, beat, async ? 5 : 2)) return true;
        if (!Simple(p, ctrl, sys, floor) || start > 0 && floors[start - 1].holdLength > -1 ||
            observed && QuartzHooks.Stops(false)) return true;
        int landing = plan.Landing(start, s, until, beat);
        // Native async input rereads the event clock after every fifth hit. Stay on that boundary.
        if (async) landing -= (landing - start) % 5;
        int end = landing - 1;
        for (int i = start + 1; i <= end; i++)
            if (!plan.Matches(i, floors[i].angleLength, floors[i].speed, Classify(floors[i], floors[i - 1])))
            {
                // Something retimed the chart during play. Stay native until the next start.
                Drop();
                return true;
            }
        Cross(p, ctrl, sys, c, floors, start, end, s, Math.Max(song, until), __0);
        p.keyTimes.Clear();
        p.Hit(__0, true);
        return false;
    }

    private static bool Simple(scrPlayer p, scrController ctrl, PlanetarySystem sys, scrFloor floor)
    {
        // Editor Play leaves the controller disabled, so currentState stays stale. The state machine is live.
        if (scrController.coopMode || GCS.d_stationary || GCS.d_drumcontroller || GCS.typingMode || GCS.bb || ADOBase.isMobile ||
            !p.alive || !p.responsive || p.isReunifying || p.holding || p.invincible || p.keyLimiterOverCounter > 0 ||
            p.tapsOnThisFloor != 0 || p.missesOnCurrFloor.Count != 0 || p.failBar.DidFail(false) ||
            p.midspinInfiniteMargin != floor.midSpin || !ctrl.gameworld || ctrl.paused || ctrl.isPuzzleRoom ||
            ctrl.currentState != States.PlayerControl && ctrl.state != States.PlayerControl || ctrl.noFailInfiniteMargin || ctrl.multipressAndHasPressedFirstPress ||
            ctrl.conditionalFloor && ctrl.conditionalFloor.perfectEffects.Count != 0 ||
            floor.holdLength > -1 || floor.freeroam || floor.freeroamGenerated || floor.numPlanets != sys.planetList.Count ||
            sys.speed != floor.speed || sys.isCW == floor.isCCW || ADOBase.playerManager.deadPlayersQueue.Count != 0 ||
            ADOBase.isCLS || ADOBase.isFreeroamScene || ADOBase.playerIsOnIntroScene || ADOBase.levelSelect ||
            scrBackgroundBars.instance || VirtualAvatarCanvas.instance) return false;
        foreach (var planet in sys.planetList)
            // Emoji faces draw random numbers on every hit.
            if (!planet || planet.planetRenderer.emojiMode || Cosmetic(planet).IsActive()) return false;
        return true;
    }

    private static void Cross(scrPlayer p, scrController ctrl, PlanetarySystem sys, scrConductor c, List<scrFloor> floors,
        int start, int end, BurstPlan.State s, double song, long? tick)
    {
        var tracker = p.marginTracker;
        var camera = ctrl.camy;
        var texts = ADOBase.playerManager.hitTextManager;
        var meter = ctrl.errorMeter && Persistence.hitErrorMeterSize != ErrorMeterSize.Off ? ctrl.errorMeter : null;
        float pitch = c.song.pitch;
        double bpm = c.bpm, beat = c.crotchetAtStart, elapsed = 0;
        if (tick.HasValue) elapsed = (double)(tick.Value - AsyncInputManager.offsetTick) / 10000000.0;
        // The HUD keeps one label and one tick for a frame of perfect hits. Without it every hit has its own.
        bool merge = RenderGuard.Active<DOTweenBatchAndHudHandlesModule>(), shown = false, ticked = false;
        int label = end, planets = sys.planetList.Count, blinks = 0, spins = 0, run = 0;
        var last = HitMargin.XPerfect;
        while (label > start && (floors[label].hideJudgment || floors[label].auto || floors[label - 1].midSpin)) label--;
        var planet = sys.chosenPlanet;
        var position = planet.transform.position;
        var prior = floors[start];
        for (int i = start + 1; i <= end; i++)
        {
            var floor = floors[i];
            float rate = (float)(bpm * s.Speed);
            floor.grade = tick.HasValue
                ? scrMisc.GetHitMarginInSec(GCS.difficulty, elapsed - AsyncInputUtils.GetSongPositionAt(c, floor.entryTime), rate, pitch, floor.marginScale)
                : scrMisc.GetHitMarginInDeg(GCS.difficulty, (float)s.Angle, (float)s.Target, s.CW, rate, pitch, floor.marginScale);
            if (floor.tapsSoFar < 1) floor.tapsSoFar = 1;
            var margin = prior.midSpin ? HitMargin.Midspin : floor.auto ? HitMargin.Auto : HitMargin.XPerfect;
            bool scored = margin.IsPlayerHitMargin();
            tracker.hitMargins.Add(margin);
            tracker.hitMarginsCount[(int)margin]++;
            if (scored) tracker.playerHitMarginCount++;
            tracker.xScore += margin.ToXScore();
            if (margin == HitMargin.Midspin) spins++;
            else
            {
                if (margin != last)
                {
                    if (observed) QuartzHooks.Replay(last, run);
                    last = margin;
                    run = 0;
                }
                run++;
            }

            var old = planet;
            planet.cachedAngle = s.Angle;
            Moving(planet) = planet = planet.next;
            planet.currfloor = floor;
            p.onHit(floor);
            float exit = (float)s.Target, miss = (float)(s.Target - s.Angle), turn = exit;
            plan.Step(i, ref s, song, beat);
            planet.SetSnappedLastAngle(s.Snapped);
            planet.SetTargetExitAngle(s.Target);
            planet.angle = s.Angle;
            if (!floor.hasLit) camera.RotateSmooth(floor.rotatecamera);
            if (floor.stickToFloor) turn -= (floor.transform.rotation.eulerAngles - floor.startRot).z * (MathF.PI / 180f);
            position += new Vector3(Mathf.Sin(turn), Mathf.Cos(turn), 0f) * ctrl.tileSize * floor.radiusScale;
            LastMoved(planet) = planet.prev;
            planet.storedPosition = position;
            // Only the last landing of each planet, or one with a label, can be seen.
            bool show = !floor.hideJudgment && !prior.midSpin &&
                (!merge || margin != HitMargin.XPerfect || !shown || i == label);
            if (show || i > end - planets) planet.transform.position = position;
            floor.LightUp();
            BeatAndFloorFastPathModule.RepeatColor(floor);
            if (show)
            {
                texts.ShowHitText(margin, planet, miss, 0);
                shown |= margin == HitMargin.XPerfect;
            }
            if (meter && scored && !ticked)
            {
                ticked = merge && margin == HitMargin.XPerfect && Average(meter) == 0;
                meter.AddHit(0f, margin, 1f, old, prior);
            }
            if (!floor.midSpin) blinks++;
            prior = floor;
        }
        if (observed)
        {
            QuartzHooks.Replay(last, run);
            QuartzHooks.Replay(HitMargin.Midspin, spins);
            QuartzHooks.ReplayMoves(end - start);
        }
        sys.chosenPlanet = planet;
        sys.speed = s.Speed;
        sys.isCW = s.CW;
        ctrl.currentSeqID = ctrl.lastCamPulseFloor = end;
        p.midspinInfiniteMargin = prior.midSpin;
        p.lastHit = s.Last;
        if (blinks > 0 && scnEditor.instance is { } editor && editor)
        {
            Blinks(editor) += blinks - 1;
            editor.OttoBlink();
        }
    }
}
